from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_ai_final_send_rechecks_committed_context_and_current_business_policy():
    code = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    start = code.index("Func<bool> preSendGuard = () =>")
    end = code.index("bool sendOk;", start)
    guard = code[start:end]
    assert "ShopReceptionPolicy.BlockOutgoing(" in guard
    assert "burst.ShopKey, workflowDecision != null" in guard
    assert "IsContextKnowledgeCurrent(" in guard
    assert "BuyerReplyOutputGuard.TryNormalizeForBuyer" in guard
    assert "PreSendAnswerValidator.Validate(" in guard
    assert "validation.Action != AnswerValidationAction.Pass" in guard
    assert "noticeValidation.Reason" in guard
    assert "validation.Reason" in guard
    assert "BuyerReplyOutputGuard.TryNormalizeForBuyer" in guard
    assert "outputReason" in guard
    assert "本门禁不替换答案" in guard
    assert "burst.SessionGeneration" in guard
    windows = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "separate conjunctive conclusions may use separate approved facts" in windows
    assert "one approved premise cannot prove a second conjunctive conclusion" in windows
    assert "preSendGuard" in code[end:code.index("catch (OperationCanceledException)", end)]
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = bridge[bridge.index("internal static bool IsContextKnowledgeCurrent"):bridge.index("private static string SafeContext")]
    assert "LoadCommittedRecord(seller, record.Id)" in method
    assert "EditorRecordFingerprint(record)" in method
    assert "EditorRecordFingerprint(committed)" in method
    assert "ShopReceptionPolicy.IsQuarantined" in method


def test_recall_filters_inapplicable_candidates_before_bounded_ranking():
    code = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    recall = code[code.index("private static HashSet<int> Recall"):code.index("private static KnowledgeV2Match Score")]
    exact = recall.split("var applicableExact =", 1)[1].split("var exactIds =", 1)[0]
    broad = recall.split("var ordered =", 1)[1].split("var broadCount =", 1)[0]
    assert "IsApplicable(snapshot.Records[i]" in exact
    assert "IsApplicable(snapshot.Records[i]" in broad
    assert "var broadCount = Math.Min(ordered.Count, 96 - exactIds.Count)" in recall
    assert "selected.UnionWith(ordered.Take(broadCount))" in recall
    assert "OrderByDescending(i => KnowledgeV2AuthorityPolicy.IsProductionApproved" in recall
    assert "new HashSet<int>(exactIds)" in recall


def test_remote_scan_binds_exact_checkpoint_before_contact_work_and_recovers_no_mutation():
    scan = read("src/Bot/Knowledge/ChatHistoryScanService.cs")
    bound = scan.index("options.OnCheckpointBound(checkpoint.Id, evidence.Record.RunId)")
    assert scan.index("BuyerHistoryScanCheckpointStore.Save(seller, checkpoint);") < bound
    assert bound < scan.index("FindConnectedQnByShopKey(shopKey)", bound)
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    recovery = sync[sync.index("private static JObject RecoverInterruptedKnowledgeOperation"):sync.index("private static void StartKnowledgeOperation")]
    assert "ReadBoundRun(" in recovery
    assert 'checkpoint.State == "completed"' in recovery
    assert "checkpoint.Contacts.Count > 0" in recovery
    assert "checkpoint.Completed.Count == checkpoint.Contacts.Count" in recovery
    assert '["coverage_verified"] = false' in recovery
    assert 'completed ? "completed" : "interrupted"' in recovery
    assert "ExecuteKnowledgeOperationAsync" not in recovery
    assert "Latest(" not in recovery
    assert 'receipt["checkpoint_id"] = checkpointId;' in sync
    assert 'receipt["run_id"] = runId;' in sync
    store = read("src/Bot/Knowledge/BuyerHistoryScanCheckpointStore.cs")
    assert "string.Equals(value.LastRunId, runId, StringComparison.Ordinal)" in store


def test_both_vision_senders_use_current_shop_facts_and_preserve_context_decision():
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    guard = vision[vision.index("internal static bool CanSendCurrentAnswer"):vision.index("private static void ApplyImageKnowledgeContext")]
    assert "ShopSettingsScope.Enter(shop, false)" in guard
    assert "ShopReceptionPolicy.BlockOutgoing(" in guard
    assert "IsMatchCurrent(" in guard
    assert "IsSelectedKnowledgeCurrent(" in guard
    assert "IsContextKnowledgeCurrent(" in guard
    assert "AllowsUnresolvedKnowledgeReply(" in guard
    assert "PreSendAnswerValidator.Validate(" in guard
    assert "result.Answer = learned.Answer" not in vision
    assert "result.ContextKnowledgeDecision = localDecision.ContextKnowledgeDecision" in vision
    ocr = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    assert "ContextKnowledgeDecision = decision" in ocr
    assert "MatchedImageKnowledgeFingerprint = imageKnowledgeMatch" in ocr
    for path, anchor in [
        ("src/Bot/ChromeNs/QN.cs", "Func<bool> visionPreSendGuard = () =>"),
        ("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs", "Func<bool> preSendGuard = () =>"),
    ]:
        pipeline = read(path)
        start = pipeline.index(anchor)
        end = pipeline.index("bool sendOk;", start)
        assert "VisionRequestService.CanSendCurrentAnswer(" in pipeline[start:end]


def test_remote_mutations_have_durable_receipts_and_recovery_does_not_reexecute():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    rollback = repo[repo.index("public static bool TryRollbackLastBotCorrection"):repo.index("internal static bool TryDeleteEditorRecords")]
    assert 'RemoteMutationReceipt(operationReceipt, "rollback")' in rollback
    assert "writes.Add(receipt)" in rollback
    assert "SaveRecordsInTransaction(writes)" in rollback
    cas = repo[repo.index("internal static bool TryReplaceAllIfUnchanged"):repo.index("internal static int ResumePortableImport")]
    assert 'RemoteMutationReceipt(operationReceipt, "conflict_resolve")' in cas
    assert "replacementRows.Add(receipt)" in cas
    assert "ReplaceRecordsInTransaction(" in cas
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    recovery = sync[sync.index("private static JObject RecoverInterruptedKnowledgeOperation"):sync.index("private static void StartKnowledgeOperation")]
    assert "HasRemoteMutationReceipt(" in recovery
    assert "HasCommittedCandidateOutcome(" in recovery
    assert "ExecuteKnowledgeOperationAsync" not in recovery


def test_terminal_knowledge_operation_receipts_have_explicit_phases():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    start = sync[sync.index("private static void StartKnowledgeOperation"):
                 sync.index("private static async Task<JObject> ExecuteKnowledgeOperationAsync")]
    assert 'result["phase"] = "completed";' in start
    assert 'result["phase"] = "cancelled";' in start
    assert 'result["phase"] = "failed";' in start


def test_revision_sync_merges_only_immutable_history_and_checkpoint_atomically():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    apply = repo[repo.index("internal static bool ApplyRevisionSyncResponse"):repo.index("internal static Dictionary<string, long> GetCommittedRevisionCandidateReceipts")]
    assert "JToken.DeepEquals" in apply
    assert "RevisionSyncCheckpointKey(scope)" in apply
    assert 'response["source_devices"] as JObject' in apply
    assert 'key + ":sources:" + property.Name' in apply
    assert "SaveRecordsInTransaction(writes)" in apply
    assert "ToRow(" not in apply
    assert "ReplaceRecordsInTransaction(" not in apply
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert '"/api/runtime/v1/bot-web/knowledge-v2-revision-sync"' in cloud


def test_atomic_fact_projection_revalidates_nonempty_revision_provenance():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    start = repo.index("private static List<KnowledgeV2AtomicFactRow> EnsureAtomicProjection")
    end = repo.index("\n        // Derive and compare the complete before/after atom sets", start)
    projection = repo[start:end]
    assert "AtomicFactVersion(snapshot) != version" in projection
    assert ".ThenByDescending(x => x.Id, StringComparer.Ordinal)" in projection
    assert "a.RevisionId == b.RevisionId" in projection
    assert "a.EvidenceReference == b.EvidenceReference" in projection
    assert "stored.All(x => !string.IsNullOrWhiteSpace(x.RevisionId)" not in projection
    windows = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "forged-source" in windows
    assert "Forged non-empty atomic provenance is repaired" in windows


def test_rule_version_and_snapshot_generation_are_rechecked_on_send():
    visual = read("src/Bot/ChromeNs/VisualUnderstandingRuleService.cs")
    assert "best == null || tied" in visual
    assert "RuleFingerprint = RuleFingerprint(best)" in visual
    assert "return TryMatch(shopId, seller, ocrText, out current)" in visual
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    assert "VisualUnderstandingRuleService.IsMatchCurrent(" in vision
    assert "result.MatchedVisualRuleOcrText" in vision
    assert "result.MatchedVisualRuleFingerprint = localDecision.MatchedVisualRuleFingerprint" in vision
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "decision.SnapshotGeneration = snapshot.Generation" in repo
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    assert bridge.count("IsDecisionSnapshotCurrent(seller,") >= 3


def test_real_windows_sqlite_crash_injection_is_ci_gated():
    workflow = read(".github/workflows/windows-build.yml")
    assert "test-knowledge-v2-sqlite-recovery.ps1" in workflow
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "5001" in script and "ReadTable($rowType)" in script
    assert "RunInTransaction" in script and "SaveRecordsInTransaction" in script
    assert "Stop-Process -Id $PID -Force" in script
    assert "before-marker" in script and "after-marker" in script
    assert "receipt.Value -eq 'rollback'" in script
    assert "reload_rebuild_recall_p95_ms" in script


def test_remote_candidate_recovery_needs_exact_claim_receipt():
    revision = read("src/Bot/Knowledge/KnowledgeEngineV2RevisionService.cs")
    recover = revision[revision.index("internal static bool HasCommittedCandidateOutcome"):revision.index("public static bool RejectCandidate")]
    assert "HasRemoteMutationReceipt(seller, operationReceipt, action)" in recover
    assert "receipt.CandidateId == candidateId" in recover
    assert "row.ResolutionNote ==" not in recover
    assert "KnowledgeV2CandidateMutationReceiptRow" in revision
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    apply = repo[repo.index("internal static bool TrySaveEditorRecord"):repo.index("internal static string EditorRecordFingerprint")]
    assert 'RemoteMutationReceipt(operationReceipt, receiptAction)' in apply
    assert '"revision_apply"' in apply and '"atomic_revise"' in apply and '"atomic_rollback"' in apply
    assert "state.Db.SaveRecordsInTransaction(writes)" in apply


def test_followups_preserve_product_scope_and_overflow_and_compact_tombstones():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "memory.ProductEvidenceConflict" in semantics
    assert "memory.ProductReferenceOverflow" in semantics
    assert "query.ProductReferenceOverflow = true" in semantics
    assert "前一个|后一个|前面那个|后面那个" in semantics
    assert "else if (memoryProducts.Count > 1)" in semantics
    assert "memory.Entities.Where(IsProductEntity)" in semantics
    assert "queryEntities.Where(IsProductEntity)" in semantics
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "current.ProductEvidenceConflict = query.ProductEvidenceConflict" in index
    assert "ProductReferenceOverflow = memory.ProductReferenceOverflow" in index
    assert "current.ProductReferenceOverflow = query.ProductReferenceOverflow" in index
    windows = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "later ordinal resolves previous pronoun ambiguity" in windows
    assert "long front ordinal question is context-dependent" in windows
    assert "long front ordinal object question is context-dependent" in windows
    assert "unique model attributes form one composite object" in windows
    assert "unqualified ordinal is ambiguous across product and model dimensions" in windows
    assert "explicit model ordinal resolves model dimension" in windows
    assert "ordinal cannot resolve truncated product memory" in windows
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert "ShouldCompactSnapshot(next)" in incremental
    assert "next.Records.Where(IsIndexableRecord)" in incremental


def test_cross_scope_conflicts_are_visible_but_never_bulk_disabled():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'var key = "scope-review:"' in service
    assert "RequiresScopeReview = true" in service
    assert "KnowledgeEngineV2Semantics.ProductScopesOverlap(left, right)" in service
    assert "conflict != null && conflict.RequiresScopeReview" in service
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    assert "conflict.RequiresScopeReview" in ui
    web = read("services/api-control-plane/static/bot-web-v2-operations.js")
    assert 'x.RequiresScopeReview?(x.AtomicIndexKey?' in web
    assert 'data.CanBatch?' in web
    assert 'atomic_conflict_preview' in web
    # Only the preview is allowed for a scope-review group. The old
    # destructive keep/disable action remains in the non-review branch.
    assert ']]:[]):[' in web
    assert "y.ProductIds" in web and "y.Exclusions" in web


def test_corpus_version_fences_all_active_mutation_paths_before_commit():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "Interlocked.Increment(ref state.CorpusVersion)" in repo
    assert "LoadSnapshotCorpus" in repo and "ReadTableStrict<KnowledgeV2RecordRow>()" in repo
    lines = repo.splitlines()
    for i, line in enumerate(lines):
        if "state.Db.SaveOneRecord(ToRow" in line or "state.Db.SaveRecordsInTransaction(new List<object> { ToRow" in line:
            assert "MarkCorpusMutation" in line or "MarkCorpusMutation" in lines[i - 1]
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "existing.CorpusVersion == KnowledgeEngineV2Repository.GetCorpusVersion(seller)" in index
    assert "snapshot.CorpusVersion = version" in index
    inc = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert "version != current.CorpusVersion + 1" in inc and "id, mutationId" in inc
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "current.CorpusVersion != KnowledgeEngineV2Repository.GetCorpusVersion(seller)" in public
    assert "TouchSnapshot(current)" in public


def test_claim_scoped_numbers_and_recall_overflow_are_final_send_gates():
    val = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "HasUnverifiedScopedNumbers(scopedQuestion" in val
    assert "NumericKindAt(source, candidate) == NumericKindAt(claim, number)" in val
    assert "QualifiersCompatible(clause" in val
    assert "fact.Products.Contains(id" in val
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "var exactReserve = exactQuestionPriority ? 96 : 48;" in index
    assert "applicableExact.Take(exactReserve)" in index
    assert "snapshot, exactIds, omittedExact" in index
    assert "ordered.Skip(broadCount).Concat(omittedExact)" in index
    assert "query.RecallBudgetAmbiguous" in index
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "decision.HasConflict = query.RecallBudgetAmbiguous" in public


def test_scoped_relation_guards_do_not_pool_products_or_named_objects():
    val = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "ClauseOwnsProduct(fact, candidate, id)" in val
    assert "QuestionForProduct(question, id)" in val
    assert "NamedObjectScopeCompatible(clause, candidate, scopedQuestion" in val
    assert "NamedObjects(source).Count == 0 ? title : string.Empty" in val
    assert "explicitIds.All(x => fact.Products.Contains(x" in val
    assert "CapabilityFeatures(scopedQuestion)" in val
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "SplitIndependentProductQuestions(parent)" in service
    assert "NormalizeProductIds(record.ProductIds).Count == 1" in service
    assert "match.ContextQuery = query" in service
    assert "decision.CanDirectReply = false" in service
    assert "eligible.Any(x => !ReferenceEquals(x, best)" in service
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert 'atom.StartsWith("syn:"' in semantics
    assert "if (contradictory) return null;" in semantics
    assert "ids.Count == 1 && ids[0] == product" in semantics


def test_generated_causal_and_status_conclusions_need_direct_scoped_evidence():
    val = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    validate = val[val.index("public static AnswerValidationResult Validate"):
                   val.index("public static string BuildEvidenceText")]
    assert "HasUnverifiedDerivedConclusions(" in validate
    assert "DerivedStateClaim" in val
    assert "StandaloneBusinessStateClaim" in val
    assert "会员开通" in val
    assert "(?=$|[，,。；;！？!?\\s])" in val
    assert "InferenceConnector" in val
    assert "InferenceConnector.Matches(source)" in val
    assert "NormalizeInferenceFragment" in val
    assert "原因在于|原因是|是因为|是由于" in val
    assert "ExtractConclusionClauses" in val
    assert 'Regex.Split(candidate, @"(?:并且|而且|以及|同时|且)")' in val
    assert "HasDirectConclusionEvidence" in val
    assert "ClauseOwnsProduct(fact, candidate, productId)" in val
    assert "NamedObjectScopeCompatible(claim, candidate, scopedQuestion" in val
    assert "NamedObjects(candidate).Concat(NamedObjects(title))" in val
    assert "QualifiersCompatible(claim, candidate + " in val
    assert "productIds.All(id => HasDirectConclusionEvidence(" in val
    assert "nonKnowledgeEvidence.Replace(fact.Answer, string.Empty)" in val
    assert "IsNonAssertiveFactClause(clause)" in val
    assert "FactAssertionClauses(answer)" in val
    assert "FactAssertionClauses(answer).Any(IsNonAssertiveFactClause)" in val
    assert "发送前语义事实校验主张拆分" in val
    assert '.Replace("就已", "已")' in val
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    guard = pipeline[pipeline.index("Func<bool> preSendGuard = () =>"):
                     pipeline.index("bool sendOk;", pipeline.index("Func<bool> preSendGuard = () =>"))]
    assert "PreSendAnswerValidator.Validate(" in guard
    assert "validation.Action != AnswerValidationAction.Pass" in guard


def test_cross_turn_fact_states_are_scoped_updated_conflict_checked_and_expired():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    fact = models[models.index("internal sealed class KnowledgeV2ConversationFact"):
                  models.index("internal sealed class KnowledgeV2WorkingMemory")]
    assert "public decimal? NumericValue" in fact and "public string Unit" in fact
    assert "public bool IsConflicted" in fact
    assert "public string TextValue" in fact
    assert "public string ObjectId" in fact
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    extract = semantics[semantics.index("internal static List<KnowledgeV2ConversationFact> ExtractConversationFacts"):
                        semantics.index("internal static bool? ExplicitConditionEvidence")]
    assert "CurrentConditionClauses(text)" in extract
    assert "ReadConditionEvidence(evidenceText, subject" in extract
    assert "numericValues.Count > 1" in extract
    assert "SensitiveConversationFact.IsMatch" in extract
    assert "HasCollectiveConversationFactScope" in extract
    assert "query.IsOrdinalProductReference" in extract
    assert "var queryProductIds = (query.Entities" in extract
    assert "queryProductIds.Count == 1" in extract
    assert "IsProductScopedConversationFact(numericSubject, numericPredicate)" in extract
    assert "memoryProducts" not in extract
    region = extract[extract.index("if (region.Success)"):extract.index("var subjectMatches")]
    assert "ProductId = string.Empty" in region and "ObjectId = string.Empty" in region
    parse = semantics[semantics.index("public static KnowledgeV2Query Parse"):
                      semantics.index("internal static bool IsProductEntity")]
    assert "FactStates" in parse and "ObservedAt >= DateTime.Now.AddMinutes(-45)" in parse
    assert "query.ConditionEvidence" in parse and "query.ContextFacts" in parse
    assert "CurrentConditionEvidence = staleObservation ? string.Empty : BuildCurrentConditionEvidence(message)" in parse
    assert "呢[！!]?$" in semantics
    assert "BuildCurrentConditionEvidence" in semantics
    assert "!staleObservation" in parse
    assert "query.CurrentConditionEvidence" in semantics
    assert "query.CurrentConditionEvidence ?? BuildCurrentConditionEvidence(query.Original)" in semantics
    assert "query.CurrentConditionEvidence" in semantics[semantics.index("private static string CombinedConditionEvidence"):semantics.index("private static bool ScopeTermMatches")]
    assert "currentFacts.Select(FactStateKey)" in parse
    assert "updatedFactKeys.Contains(FactStateKey(x))" in parse
    assert "activeFacts.Concat(currentFacts)" in parse
    assert "ResolveOrdinalProductIndex" in parse
    assert "ExtractNamedObjectReferences(message)" in parse
    assert "ambiguousObjectGroups.Count == 0 && memoryObjects.Count > 0" in parse
    assert "ambiguousObjectGroups.Count == 1 && objectGroups.Count == 1" in parse
    assert "HasMultipleObjectValuesPerKind(memory.ObjectReferences)" in parse
    assert "HasExplicitOrdinalTarget(query.Normalized" in parse
    assert "query.ObjectEvidenceConflict = true" in parse
    assert "memory.ObjectReferenceOverflow" in parse
    assert "query.ObjectReferenceOverflow = true" in parse
    assert "ambiguousObjectGroups[0].ElementAt(objectIndex)" in parse
    assert "query.ObjectReferences.AddRange(memoryObjects)" in parse
    assert "IsConversationFactObjectApplicable(x, requestedObjects, query.ObjectEvidenceConflict)" in parse
    assert "fact.CompositeObjectScope.Split" in semantics
    assert "ObjectId = latest.ObjectId" in semantics
    assert "Compact(fact.ObjectId)" in semantics
    assert "memoryProducts.Count > 1" in parse and "query.ProductEvidenceConflict = true" in parse
    assert "CombinedConditionEvidence(query)" in semantics
    assert "EvaluateConditionAtom(conditionEvidence, term)" in semantics
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    get = index[index.index("private static KnowledgeV2WorkingMemory GetWorkingMemory"):
                index.index("private static void UpdateWorkingMemory")]
    update = index[index.index("private static void UpdateWorkingMemory"):
                   index.index("private static void SweepExpiredWorkingMemoryIfDue")]
    assert "FactStates = facts" in get
    assert "memory.LastObservedAt == DateTime.MinValue" in get
    assert "if (lastObservedAt < now.AddMinutes(-45)) return null" in get
    assert "ObservedAt >= now.AddMinutes(-45)" in get
    assert "ExtractConversationFacts(" in update and "buyerAuthoredMessage, query, current, eventTime" in update
    assert "BuildCurrentConditionEvidence(buyerAuthoredMessage)" in update
    assert "FactStateKey(x)" in update
    assert "current.LastObservedAt" in update
    assert "var memoryExpired = lastObservedAt < now.AddMinutes(-45)" in update
    assert "eventTime < now.AddMinutes(-45)" in update
    assert "before creating a cache entry" in update
    sweep = index[index.index("private static void SweepExpiredWorkingMemoryIfDue"):]
    assert "var idle = now - lastObservedAt" in sweep
    assert "fact.ObservedAt < existing.ObservedAt" in update
    assert "fact.ObservedAt > existing.ObservedAt" in update
    assert "existing.IsConflicted || fact.IsConflicted" in update
    assert "existing.TextValue, fact.TextValue" in update
    assert "existing.TextValue = null" in update
    assert "Take(32)" in update
    assert "!query.IsOrdinalProductReference" in update
    ps = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "cross-turn scoped fact satisfies required condition" in ps
    assert "cross-turn natural numeric condition evaluated" in ps
    assert "ambiguous multi-product pronoun fails closed" in ps
    assert "ordinal follow-up preserves original multi-product order" in ps


def test_fact_memory_uses_source_event_order_not_worker_arrival_order():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    memory = models[models.index("internal sealed class KnowledgeV2WorkingMemory"):]
    assert "public DateTime LastObservedAt" in memory
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "ParseWithObservationTime(" in semantics
    assert "memory.LastObservedAt > observationTime" in semantics
    assert "query.ObservedAt = observationTime" in semantics
    assert "query.ObservedAt >= DateTime.Now.AddMinutes(-45)" in semantics
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "ResolveBuyerMessageObservedAt(seller, buyer, shop.ShopKey, message)" in public
    assert "sourceObservedAt.HasValue" in public
    assert "query.UserOriginal = buyerAuthoredMessage" in public
    assert "buyerAuthoredMessage" in read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    assert "ResolveBurstObservedAt(burst)" in bridge
    assert "ReceivedAt" in bridge
    assert "originalBuyerMessage = burst.CombinedQuestion" in bridge
    assert "sourceObservedAt, originalBuyerMessage" in bridge
    assert "UserOriginal = originalBuyerMessage" in bridge
    assert "GetRecentTurns(" in public
    assert "PreciseTimeTicks" in public and "turn.Timestamp" in public
    assert "ParseWithObservationTime(message, memory, observedAt)" in public
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "LastObservedAt = memory.LastObservedAt" in index
    assert "ObjectReferences = (memory.ObjectReferences ?? new List<string>()).ToList()" in index
    assert "current.ObjectEvidenceConflict = query.ObjectEvidenceConflict" in index
    assert "current.ObjectReferenceOverflow = query.ObjectReferenceOverflow" in index
    assert "eventTime < current.LastObservedAt" in index
    assert "Two different assertions with indistinguishable source times" in index
    assert "query.ContextFacts = new List<KnowledgeV2ConversationFact>()" in index
    assert "query.ContextFacts = relevantFacts.Select(" in index
    assert "query.ConditionEvidence = string.Join" in index
    assert "query.CurrentConditionEvidence = string.Empty" in index
    assert "conflictedCurrentKeys" in index
    assert "query.CurrentConditionEvidence = newFacts.Any(" in index
    assert "ScopeConversationFactsToQueryContext" in index
    assert "var priorProductIds = (current.Entities" in index
    assert "sameSingleProductScope" in index
    assert "QuarantineUnscopedProductFactsForScopeChange(" in index
    assert "QuarantineUnscopedObjectFactsForScopeChange(" in index
    assert "IsObjectScopedConversationFact(x.Subject, x.Predicate)" in index
    assert "IsObjectScopedConversationFact" in semantics
    assert "(prior.Count == 0 && requested.Count == 0) || sameSingleProductScope" in index
    assert "fact.IsConflicted = true" in index
    assert "IsProductScopedConversationFact(x.Subject, x.Predicate)" in index
    assert "fact.IsConflicted = true" in index
    assert "canInheritSingleProduct && !fact.IsConflicted" in semantics
    assert "memoryExpired ? new List<string>() : priorProductIds" in index
    assert "ScopeConversationFactsToQueryContext" in semantics
    assert "query.ContextDependent" in semantics
    assert "priorProducts.Count == 1" in semantics
    assert "string.Equals(productIds[0], priorProducts[0]" in semantics
    assert "originalAtom" in semantics
    assert "return EvaluateConditionAtom(CombinedConditionEvidence(query), originalAtom)" in semantics
    assert "IsProductScopedConversationFact(subject, predicate)" in semantics
    assert "queryProductIds.Count == 1" in semantics
    assert "queryProductIds[0]" in semantics
    assert "BuildCurrentConditionEvidence(buyerAuthoredMessage)" in index
    assert "existing.NumericValue.HasValue != fact.NumericValue.HasValue" in index


def test_auto_synonym_discovery_uses_verified_human_pairs_without_model_hint_gate():
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    helper = learning[learning.index("private static List<Tuple<string, string>> FindVerifiedBuyerQuestionAliases"):
                      learning.index("private static bool ApplyAiGeneratedKnowledgeContent")]
    assert "GetTurnMessageIds(buyerTurn)" in helper
    assert "GetTurnMessageIds(humanTurn)" in helper
    assert "TryCreateVerifiedNewKnowledgeCandidate(" in helper
    assert "AnswerFactsCompatible(sourceAnswer, verifiedPair.Answer)" in helper
    assert "AreQuestionSemanticsEquivalent(sourceQuestion, aliasQuestion" in helper
    equivalence = learning[learning.index("private static bool AreQuestionSemanticsEquivalent"):
                          learning.index("private static List<Tuple<string, string>> FindVerifiedBuyerQuestionAliases")]
    assert "sourceParsed.Intent" in equivalence and "aliasParsed.Intent" in equivalence
    assert "sourceParsed.Predicate" in equivalence and "aliasParsed.Predicate" in equivalence
    assert "capabilityIntents.Contains" in equivalence
    assert "capabilityPredicates.Contains" in equivalence
    assert "为什么|怎么解决|如何修复" in equivalence
    assert "sourceProducts.SetEquals(aliasProducts)" in helper
    assert "TextSimilarity(sourceQuestion, aliasQuestion) < 0.45" not in helper
    apply = learning[learning.index("private static bool ApplyAiGeneratedKnowledgeContent"):
                     learning.index("private static HashSet<string> ExtractKnowledgeNumericFacts")]
    assert ".Where(x => proposedAliasHints.Count > 0" not in apply
    assert "verifiedAlias.Evidence" in apply
    assert "evidenceCandidate.AliasEvidenceRefs = aliasEvidenceRefs" in apply
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "IEnumerable<string> aliasEvidenceRefs" in repo
    assert "alias-evidence:" in repo and "normalizedAliasEvidenceRefs" in repo


def test_natural_language_conditions_compile_to_bounded_scoped_expressions():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    compiler = semantics[semantics.index("internal static string TryExtractNaturalConditionExpression"):
                         semantics.index("private static bool IsUnsafeNaturalCondition")]
    assert "ExtractProductIds(part)" in compiler
    assert "HasCollectiveConversationFactScope(part)" in compiler
    assert '"on:" + id + ":" + inner' in compiler
    assert "NormalizeNaturalConditionAtom(clean)" in compiler
    assert "(?<!\\d)[，,；;]|[，,；;](?!\\d)" in compiler
    assert 'part == "同时"' in compiler
    assert "string.Join(pendingOperator" not in compiler
    assert "private static bool IsUnsafeNaturalCondition" in semantics
    assert "TryEvaluateNumericCondition" in semantics
    assert "TryEvaluateNumericFactCondition" in semantics
    assert "query.ContextFacts" in semantics
    assert "EvaluateConditionAtom(query, atom)" in semantics
    assert "syn:付款成功/已付款/已支付" in semantics
    assert "syn:已开通/已激活/已启用" in semantics
    assert 'if (label == "购买次数") label = "次数";' in semantics
    assert 'label == "人数" ? "人"' in semantics
    assert "var registrationDuration = Regex.Matches(clause" in semantics
    assert "var membershipDuration = Regex.Matches(clause" in semantics
    assert "addNumeric(registrationDuration" in semantics
    assert "addNumeric(membershipDuration" in semantics
    assert "foreach (var observation in observations.OrderBy" in semantics
    assert 'numericSubject == "注册时长" || numericSubject == "会员时长"' in semantics
    assert 'label == "注册") label = "注册时长"' in semantics
    assert "|可能|也许|或许|听说" in semantics
    scope_start = semantics.index("private static bool ScopeTermMatches")
    scope_end = semantics.index("\n        private static", scope_start + 50)
    scope = semantics[scope_start:scope_end]
    assert "TryExtractNaturalConditionExpression(term)" in scope
    assert "naturalValue == true" in scope
    assert "IsUnsafeNaturalCondition(term)" in scope
    assert "ambiguousProducts.Count > 1 && !HasCollectiveConversationFactScope(term)" in scope
    assert "repeatedObjectKind && !HasCollectiveConversationFactScope(term)" in scope
    assert "return !requireAffirmative" in scope
    atom = semantics[semantics.index("private static bool? EvaluateConditionAtom"):
                     semantics.index("private static bool ScopeTermMatches")]
    assert "ids.Contains(product, StringComparer.OrdinalIgnoreCase)" in atom
    assert "HasCollectiveConversationFactScope(clause)" in atom
    ps = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "natural age threshold compiles to numeric expression" in ps
    assert "natural conjunction matches explicit facts" in ps
    assert "comma-separated natural conditions compile as conjunction" in ps
    assert "comma condition rejects if either conjunct is false" in ps
    assert "natural condition cannot cross product ownership" in ps
    assert "registration duration threshold compiles" in ps
    assert "registration time phrasing compiles to the same duration fact" in ps
    assert "uncertain duration claim is not compiled" in ps
    assert "membership duration threshold evaluates against buyer fact" in ps
    assert "unsupported causal requirement fails closed" in ps


def test_multi_object_pronouns_and_fact_relations_are_scoped_end_to_end():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    query = models[models.index("internal sealed class KnowledgeV2Query"):
                   models.index("internal sealed class KnowledgeV2Match")]
    memory = models[models.index("internal sealed class KnowledgeV2WorkingMemory"):]
    assert "ObjectEvidenceConflict" in query
    assert "ObjectReferenceOverflow" in query
    assert "IsOrdinalObjectReference" in query
    assert "ResolvedObjectReference" in query
    assert "List<string> ObjectReferences" in query
    assert "ObjectEvidenceConflict" in memory
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "NamedObjectReference" in semantics
    assert "ExtractNamedObjectReferences(message)" in semantics
    assert "ExtractNamedObjectReferences(clause)" in semantics
    assert "query.IsOrdinalObjectReference" in semantics
    assert "memoryObjects.Count == 1" in semantics
    assert "query.ObjectEvidenceConflict = true" in semantics
    assert "ObjectId = objectId" in semantics
    assert "Compact(fact.ObjectId)" in semantics
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "query.ProductEvidenceConflict || query.ObjectEvidenceConflict" in public
    assert "RestrictQueryContextFactsToCurrentScope(query)" in public
    assert "actualProducts.Count > 10" in public
    assert "query.ProductReferenceOverflow = true" in public
    assert "if (actualProducts.Count == 1)" in public
    assert "query.ProductEvidenceConflict = false" in public
    assert "else if (actualProducts.Count > 1)" in public
    assert "ApplyObservedObjectScope(query, buyerAuthoredMessage, observedEvidenceText ?? evidenceText)" in public
    assert "query.ObjectEvidenceConflict = true" in public[public.index("private static void ApplyObservedObjectScope"):public.index("private static void RestrictQueryContextFactsToCurrentScope")]
    assert public.index("RestrictQueryContextFactsToCurrentScope(query)") < public.index("decision.Query = query")
    assert "买家使用了多个型号/规格对象的代词" in public
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "decision.Query.ObjectReferences" in validator
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    assert "对象范围=" in bridge
    assert "买家在本会话中明确陈述的对象事实" in bridge
    ps = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "ambiguous it across two models fails closed" in ps
    assert "first object reference resolved" in ps
    assert "numeric fact stores exact model ownership" in ps
    assert "ordinal followup preserves original object order" in ps


def test_same_time_categorical_buyer_facts_conflict_and_later_values_supersede():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert 'TextValue = region.Groups["value"].Value' in semantics
    assert "ExtractConversationFactTextValue(clause, subject, predicate)" in semantics
    assert "textValues.Count > 1" in semantics
    assert "TextValue = null" in semantics
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "TextValue = x.TextValue" in index
    assert "!string.Equals(existing.TextValue, fact.TextValue" in index
    assert "existing.TextValue = fact.TextValue" in index
    ps = read("tests/windows/test-knowledge-v2-fact-scope.ps1")
    assert "same-time region disagreement is unknown" in ps
    assert "latest categorical region value retained" in ps



def test_bot_correction_rollback_cannot_undo_governance_or_editor_state_changes():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    rollback = repository[
        repository.index("public static bool TryRollbackLastBotCorrection"):
        repository.index("internal static bool TryDeleteEditorRecords")
    ]
    options = repository[
        repository.index("internal static List<object> GetRollbackOptions"):
        repository.index("private static KnowledgeV2MetaRow RemoteMutationReceipt")
    ]
    guard = repository[
        repository.index("private static bool IsBotCorrectionRevision"):
        repository.index("public static bool TryRollbackLastBotCorrection")
    ]
    assert "IsBotCorrectionRevision(latest, before, applied)" in rollback
    assert "IsBotCorrectionRevision(latest, current, applied)" in options
    assert "current.Enabled" in guard
    assert 'current.Status, "active"' in guard
    assert 'applied.SourceType, "manual_reviewed_direct"' in guard
    for prefix in ("governance-", "knowledge-center-", "commerce-scenario-", "candidate-promotion:", "revision-candidate:", "atomic-fact:", "atomic-merge:"):
        assert prefix in guard



def test_all_production_mutations_write_revision_bound_atomic_projections():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    ranges = {
        "reviewed_direct": ("public static bool TrySaveReviewedDirectAnswer", "public static bool TryApplyCommerceScenarioScope"),
        "commerce_scope": ("public static bool TryApplyCommerceScenarioScope", "public static bool TryCreateVerifiedSessionKnowledge"),
        "session_add": ("public static bool TryCreateVerifiedSessionKnowledge", "private static bool TryPublishVerifiedConditionalOutcomes"),
        "buyer_direct": ("public static bool TryApplyBuyerDirect", "public static bool TryRollbackBuyerDirect"),
        "buyer_rollback": ("public static bool TryRollbackBuyerDirect", "public static bool TryCorrectBotAnswer"),
        "manual_correction": ("public static bool TryCorrectBotAnswer", "public static bool TryApplyVerifiedSessionCorrection"),
        "session_correction": ("public static bool TryApplyVerifiedSessionCorrection", "private static string RevisionSyncCheckpointKey"),
        "bot_rollback": ("public static bool TryRollbackLastBotCorrection", "internal static bool TryDeleteEditorRecords"),
        "bulk_enable": ("internal static bool TrySetEditorRecordsEnabled", "public static bool Delete"),
    }
    for name, (start, end) in ranges.items():
        method = repository[repository.index(start):repository.index(end, repository.index(start) + len(start))]
        assert "AppendAtomicProjectionWrites" in method or "BuildAtomicFactRows" in method, name
    helper = repository[
        repository.index("private static void AppendAtomicProjectionWrites"):
        repository.index("// Reads never expose stale rows as current")
    ]
    assert "BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId)" in helper



def test_commerce_scope_preservation_is_revisioned_and_atomically_projected():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("public static bool TryApplyCommerceScenarioScope"):
        repository.index("public static bool TryCreateVerifiedSessionKnowledge")
    ]
    assert "currentPreviousJson = JsonConvert.SerializeObject(current)" in method
    assert 'MessageRecordId = "commerce-scenario-preserve:"' in method
    assert 'MessageRecordId = "commerce-scenario-scope:"' in method
    assert "PreviousJson = preservedPreviousJson" in method
    assert "PreviousJson = currentPreviousJson" in method
    assert "AppendAtomicProjectionWrites(rowsToSave, preserved, preservedRevision)" in method
    assert "AppendAtomicProjectionWrites(rowsToSave, currentUpdated, currentRevision)" in method
    assert "state.Db.SaveRecordsInTransaction(rowsToSave)" in method



def test_verified_order_and_image_provenance_survives_v2_sqlite_rows_and_atomic_versions():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    record = models[
        models.index("internal sealed class KnowledgeV2RecordRow"):
        models.index("internal sealed class KnowledgeV2ManualEditRevisionRow")
    ]
    domain = models[
        models.index("public sealed class KnowledgeV2Record"):
        models.index("internal static class KnowledgeV2ConfidencePolicy")
    ]
    assert "EvidenceImageKnowledgeIdsJson" in record
    assert "EvidenceImageMessageRefsJson" in record
    assert "EvidenceOrderRefsJson" in record
    assert "EvidenceImageKnowledgeIds" in domain
    assert "EvidenceImageMessageRefs" in domain
    assert "EvidenceOrderRefs" in domain
    migration = repository[
        repository.index("private static void EnsureEvidenceColumns"):
        repository.index("private static void EnsureV2CandidateStatesNormalized")
    ]
    for column in ("EvidenceImageKnowledgeIdsJson", "EvidenceImageMessageRefsJson", "EvidenceOrderRefsJson"):
        assert column in migration
    to_row = repository[
        repository.index("private static KnowledgeV2RecordRow ToRow"):
        repository.index("private static KnowledgeV2Record FromRow")
    ]
    from_row = repository[
        repository.index("private static KnowledgeV2Record FromRow"):
        repository.index("private static List<string> ParseList")
    ]
    for prop in ("EvidenceImageKnowledgeIds", "EvidenceImageMessageRefs", "EvidenceOrderRefs"):
        assert prop + "Json" in to_row
        assert prop + " = ParseList" in from_row
    atomic = repository[
        repository.index("internal static string AtomicFactVersion"):
        repository.index("internal static List<KnowledgeV2AtomicFactRow> BuildAtomicFactRows")
    ]
    assert "record.EvidenceImageKnowledgeIds" in atomic
    assert "record.EvidenceImageMessageRefs" in atomic
    assert "record.EvidenceOrderRefs" in atomic



def test_snapshot_replacement_never_creates_orphan_atoms_or_resurrects_latest_tombstones():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    append = repository[
        repository.index("private static void AppendMissingAtomicProjections"):
        repository.index("// Only a byte-equivalent")
    ]
    replace = repository[
        repository.index("internal static bool TryReplaceAllWithAtomicMergeProofs"):
        repository.index("// Cross-store restore is a durable saga")
    ]
    assert "order by CreatedAtTicks desc, Id desc limit 1" in append
    assert "var isDelete" in append
    assert "var isDisabled" in append
    assert "拒绝复活" in append
    assert "snapshot-import:" in append
    assert "pendingRevision" in append
    assert "LoadSuppressedKnowledgeRecords(state)" in append
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in append
    assert "BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId)" in append
    assert "BuildAtomicFactRows(record, null, null)" not in append
    assert replace.index("foreach (var proof") < replace.index("AppendMissingAtomicProjections(state, normalized, replacementRows)")
    suppressed = repository[
        repository.index("private static SuppressedKnowledgeIndex LoadSuppressedKnowledgeRecords"):
        repository.index("private static bool HasOverlappingKnowledgeScope")
    ]
    assert "candidate.SourceId" in suppressed
    assert "ByVariant" in suppressed
    assert "SourceIds.Contains(candidate.SourceId)" in suppressed
    assert "HasOverlappingKnowledgeScope(suppressed, candidate)" in suppressed
    assert "candidate-promotion:%" in suppressed
    assert "CreatedAtTicks desc, Id desc" in suppressed



def test_snapshot_cache_estimator_counts_verified_image_and_order_provenance():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    estimate = index[
        index.index("private static long EstimateRecordCacheBytes"):
        index.index("private static Snapshot TouchSnapshot")
    ]
    assert "row.EvidenceImageKnowledgeIds" in estimate
    assert "row.EvidenceImageMessageRefs" in estimate
    assert "row.EvidenceOrderRefs" in estimate
    assert "AccumulateListCacheMetrics(row.EvidenceImageKnowledgeIds" in estimate
    assert "AccumulateListCacheMetrics(row.EvidenceImageMessageRefs" in estimate
    assert "AccumulateListCacheMetrics(row.EvidenceOrderRefs" in estimate
    assert "EstimateIndexKeyBytes(row.Intent, row.Predicate)" in estimate
    assert "var characters = strings.Sum" not in estimate
    assert "var entries = lists.Where" not in estimate
    assert ".SelectMany(" not in estimate
    assert ".Sum(" not in estimate


def test_large_corpus_probe_selects_single_record_cache_estimator_overload():
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "'EstimateRecordCacheBytes',$flags,$null,[type[]]@($recordType),$null)" in script
    assert "Single-record cache estimator overload was not found." in script


def test_cold_snapshot_build_reuses_precomputed_index_keys_and_atomic_facts():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    build = index[
        index.index("private static Snapshot BuildSnapshot"):
        index.index("private static void IndexAtomicFacts")
    ]
    assert "CollectRecordIndexKeys(record, exactKeys, ngramKeys, entityKeys, ngramSeen, ngramOrdered)" in build
    assert "EstimateRecordCacheBytes(\n                    record, exactKeys, ngramKeys, entityKeys, atoms)" in build
    assert "IndexAtomicFacts(snapshot, record, i, false, atoms)" in build
    assert "RecallNgrams" not in build
    assert "CountNormalizedProductIdsUpToTwo(record.ProductIds)" in build
    assert "IndexableAtomicFacts(record, productCount)" in build
    assert "var exactKeys = new HashSet<string>" in build
    assert "var ngramKeys = new HashSet<string>" in build
    assert "var entityKeys = new HashSet<string>" in build
    assert "var ngramSeen = new HashSet<string>" in build
    assert "var ngramOrdered = new List<string>" in build
    estimate = index[
        index.index("private static long EstimateRecordCacheBytes(KnowledgeV2Record row)"):
        index.index("private static void CollectRecordIndexKeys")
    ]
    assert "CollectRecordIndexKeys(row" in estimate



def test_image_and_order_provenance_ids_use_case_sensitive_normalization():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    helper = repository[
        repository.index("private static List<string> NormalizeExactList"):
        repository.index("private static KnowledgeV2RecordRow ToRow")
    ]
    assert "Distinct(StringComparer.Ordinal)" in helper
    normalize = repository[
        repository.index("private static void NormalizeForSave"):
        repository.index("private static KnowledgeV2RecordRow ToRow")
    ]
    assert "record.EvidenceImageKnowledgeIds = NormalizeExactList" in normalize
    assert "record.EvidenceImageMessageRefs = NormalizeExactList" in normalize
    assert "record.EvidenceOrderRefs = NormalizeExactList" in normalize

def test_historical_atomic_restore_and_three_way_merge_require_exact_evidence_scope():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    start = repo.index("internal static string AtomicApplicabilitySignature")
    end = repo.index("internal static bool TryBuildHistoricalAtomRestore", start)
    scope = repo[start:end]
    for field in ("EvidenceImageKnowledgeIds", "EvidenceImageMessageRefs", "EvidenceOrderRefs", "SourceType"):
        assert f"record.{field}" in scope

    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "AtomicApplicabilitySignature(baseline)" in cloud

def test_snapshot_eviction_releases_all_buyer_memory_for_exact_shop():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    trim = index[index.index("private static void TrimSnapshotCacheCore"):index.index("private static Snapshot BuildSnapshot")]
    assert "RemoveWorkingMemoryForShop(pair.Key)" in trim
    cleanup = index[index.index("private static void RemoveWorkingMemoryForShop"):index.index("private static Snapshot BuildSnapshot")]
    assert "var prefix = shop.Length + \":\" + shop;" in cleanup
    assert "StartsWith(prefix, StringComparison.Ordinal)" in cleanup
    assert "ICollection<KeyValuePair<string,KnowledgeV2WorkingMemory>>" in cleanup

    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "idleWorkingKeyA" in script and "idleWorkingKeyB" in script
    assert "otherWorkingKey" in script

def test_cloud_sync_state_baselines_are_evicted_for_disabled_and_removed_shops():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    state = cloud[cloud.index("private sealed class State"):cloud.index("private static readonly ShopScopedPathProvider")]
    assert "public int EvictWhenIdle;" in state
    settings_start = cloud.index("internal static void SetEnabledForShop")
    settings_end = cloud.index("\n        }", settings_start) + len("\n        }")
    settings = cloud[settings_start:settings_end]
    assert "EvictStateForShop(shop.ShopKey)" in settings
    queue_all = cloud[cloud.index("private static void QueueAll"):cloud.index("private static void Queue(ShopContext")]
    assert "retainedShopKeys" in queue_all and "EvictStateForShop(stateKey)" in queue_all
    queue = cloud[cloud.index("private static void Queue(ShopContext"):cloud.index("internal static void QueueSync")]
    assert "TryAcquireState(shop.ShopKey,state)" in queue
    assert "ReleaseStateAfterSync(shop.ShopKey,state)" in queue
    eviction = cloud[cloud.index("private static bool TryAcquireState"):cloud.index("private static async Task SyncOnce")]
    assert "CompareExchange(ref state.Syncing, -1, 0)" in eviction
    assert "ICollection<KeyValuePair<string,State>>" in eviction
    assert "EvictWhenIdle" in eviction

    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "Disabled shop cloud merge baseline is evicted immediately when idle" in script
    assert "Busy cloud sync state defers eviction" in script
    assert "Busy cloud sync state is evicted after sync completion" in script


def test_revision_latest_selection_has_deterministic_tiebreak_for_rollback_and_restore():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    buyer = repository[repository.index("public static bool TryRollbackBuyerDirect("):repository.index("public static bool TryCorrectBotAnswer(")]
    bot = repository[repository.index("public static bool TryRollbackLastBotCorrection("):repository.index("internal static bool TryDeleteEditorRecords(")]
    options = repository[repository.index("internal static List<object> GetRollbackOptions("):repository.index("private static KnowledgeV2MetaRow RemoteMutationReceipt(")]
    assert ".ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();" in buyer
    assert ".ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();" in bot
    assert ".ThenByDescending(x => x.Id, StringComparer.Ordinal).First()" in options
    assert ".ThenByDescending(x => x.Id, StringComparer.Ordinal).Take(200)" in options



def test_atomic_fact_prefilter_covers_all_existing_fact_families():
    source = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "if (!MayContainComparableFact(answer)) return result;" in source
    assert "if (!MayContainComparableFact(answer))" in source
    prefilter = source.split("private static bool MayContainComparableFact(", 1)[1].split(
        "internal static Dictionary<string, HashSet<string>> ComparableFactAtoms(", 1
    )[0]
    for marker in (
        "ConcreteNumberRegex.IsMatch(answer)",
        "IndexOf('已')",
        "IndexOf('未')",
        "ComparableCapabilityMarkers",
    ):
        assert marker in prefilter



def test_pre_send_validation_uses_structured_predicates_for_semantic_paraphrases_and_prerequisites():
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    approved = validator.split("private static List<ApprovedFact> ApprovedFacts", 1)[1].split(
        "private static bool ", 1
    )[0]
    assert 'Predicate = semantic.Success ? semantic.Groups["predicate"].Value : field("Predicate")' in approved
    assert 'Entities = field("Entities")' in approved
    assert 'Aliases = field("Aliases")' in approved

    direct = validator.split("private static bool HasDirectConclusionEvidence", 1)[1].split(
        "private static bool ", 1
    )[0]
    assert "HasSemanticConclusionEvidence(claim, candidate, fact, scopedQuestion, objectScopeClaim)" in direct
    assert "HasSemanticConclusionEvidence(claim, candidate, fact, question, objectScopeClaim)" in direct

    semantic = validator.split("private static bool HasSemanticConclusionEvidence", 1)[1].split(
        "private static bool HasDirectConclusionEvidence", 1
    )[0]
    assert "claimPredicate" in semantic and "factPredicate" in semantic
    assert "NormalizeIntent" in semantic
    assert "CapabilityEvidencePolarity" in semantic
    assert "AccountAccessActions" in semantic
    assert "HasPositiveAccountAccessEvidence" in semantic

    validation = validator.split("public static AnswerValidationResult Validate", 1)[1].split(
        "private static ", 1
    )[0]
    assert "HasConditionallyQualifiedCapabilityAnswer" in validation
    assert "unresolvedKnowledgeConflict" in validation
    assert "|| unresolvedKnowledgeConflict;" in validation
    assert "HasUnverifiedProductConclusion" in validator
    assert "可以(?!不).{0,8}(?:使用|用|播放|运行)" in validator
    assert "IsExplicitPrerequisiteClause" in validator
    assert "HasNarrowerScopeQualifier" in validator
    assert "HasRelatedPrerequisiteEvidence" in validator
    scoped = validator.split("internal static bool HasContradictoryScopedEvidence", 1)[1].split(
        "private static bool ", 1
    )[0]
    assert "allowConditionallyQualifiedCapabilityConflict" in scoped
    assert "ConcreteNumberRegex.Matches(claim)" in scoped
    assert "OppositeStateClaim(claim)" in scoped
    assert "IsConditionallyResolvedCapabilityConflict" in validator
    assert "approvedV2ContextEvidence" in validator
    atomic = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "approvedV2ContextEvidence = null" in atomic
    assert "PreSendAnswerValidator.IsConditionallyResolvedCapabilityConflict" in atomic
    conditional = validator.split("internal static bool HasConditionallyQualifiedCapabilityAnswer", 1)[1].split(
        "private static bool HasDirectConclusionEvidence", 1
    )[0]
    assert "fact.Products.Any(id => requestedProducts.Contains(id, StringComparer.OrdinalIgnoreCase))" in conditional
    related = validator.split("private static bool HasRelatedPrerequisiteEvidence", 1)[1].split(
        "internal static bool HasConditionallyQualifiedCapabilityAnswer", 1
    )[0]
    assert "conflictingFact.Products.Count == 0 && fact.Products.Count > 0" in related
    assert "conflictingFact.Products.Any(id => fact.Products.Contains(id, StringComparer.OrdinalIgnoreCase))" in related


def test_conditionally_qualified_capability_does_not_bypass_unqualified_opposite_facts():
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    helper = validator.split("internal static bool HasConditionallyQualifiedCapabilityAnswer", 1)[1].split(
        "private static ", 1
    )[0]
    assert "positiveClaims.Count == 0 || prerequisites.Count == 0" in helper
    assert "HasDirectConclusionEvidence" in helper
    assert "GetNarrowerScopeQualifier" in helper
    assert "IsPrerequisiteCompatibleWithNarrowScope" in helper
    assert "return false;" in helper
    assert "return hasNarrowConflict;" in helper



def test_ai_context_filter_diagnostics_cover_partial_rejections_and_global_suppression():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    build = bridge[
        bridge.index("internal static string BuildContextPromptAddon"):
        bridge.index("private static void LogContextMatchDiagnostics")
    ]
    assert "decision_missing" in build
    assert "recall_budget_ambiguous" in build
    assert "query_missing" in build
    assert "product_scope_conflict" in build
    assert "object_scope_conflict" in build
    assert "high_risk_query" in build
    assert "LogContextMatchDiagnostics(decision, rawCandidates, matches)" in build

    diagnostics = bridge[
        bridge.index("private static void LogContextMatchDiagnostics"):
        bridge.index("private static string ContextMatchRejectionReason")
    ]
    assert "source.Take(12)" in diagnostics
    assert "ReferenceEquals" in diagnostics
    assert "selected=" in diagnostics
    assert "filtered=" in diagnostics
    assert "truncated=" in diagnostics
    assert "ContextMatchRejectionReason(match, decision)" in diagnostics
    assert "top_8_rank_limit" in diagnostics
    assert "Knowledge V2 AI上下文候选过滤诊断" in diagnostics
    assert 'return "eligible_but_not_selected"' in bridge



def test_verification_questions_are_not_counted_as_affirmative_capability_or_status_claims():
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    product = validator[
        validator.index("internal static bool HasUnverifiedProductConclusion"):
        validator.index("private static List<string> CapabilityFeatures")
    ]
    polarity = validator[
        validator.index("private static IEnumerable<int> ProductAssertionPolarities"):
        validator.index("internal static bool AllowsUnresolvedKnowledgeReply")
    ]
    assert "FactAssertionClauses(answer)" in product
    assert "FactAssertionClauses(answer)" in polarity
    assert "IsNonAssertiveFactClause(raw)" in polarity
    assert "具体|目前|暂时|当前|仍|还|进一步" in validator
    assert "是否|能否|可否|有没有|是不是|能不能|可不可以" in validator
