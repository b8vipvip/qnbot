from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_standalone_semantic_faq_ignores_stale_commerce_and_recharge_context():
    commerce = read("src/Bot/ChromeNs/CommerceReplyAuthorityService.cs")
    authority = commerce[
        commerce.index("public static CommerceReplyAuthorityDecision Evaluate(ConversationStateSnapshot state)"):
        commerce.index("\n        }\n    }\n}")
    ]
    assert "IsOrderDependentQuestion(currentQuestion)" in authority
    assert "HasExplicitSemanticFrame(currentQuestion)" in authority
    assert "inheritedConversationContext" in authority

    progress = read("src/Bot/ChromeNs/ConversationProgressGuardService.cs")
    helper = progress[
        progress.index("private static bool IsIndependentSemanticQuestion"):
        progress.index("public static bool RequiresContextualHandling")
    ]
    gate = progress[
        progress.index("public static bool RequiresContextualHandling"):
        progress.index("public static void AddValidationIssues")
    ]
    assert "HasExplicitSemanticFrame(question)" in helper
    assert "IsOrderDependentQuestion(question)" in helper
    assert "截图|截屏|照片|拍照" in helper
    assert "IsIndependentSemanticQuestion(state.CurrentQuestion)" in gate
    assert gate.index("IsIndependentSemanticQuestion(state.CurrentQuestion)") < gate.index(
        "CommerceReplyAuthorityService.Evaluate(state)"
    )
    for token in (
        "HasOrderEvidence = !independentSemanticQuestion",
        "ManualRechargeOffered = !independentSemanticQuestion",
        "RechargeSubmitted = !independentSemanticQuestion",
        "NormalAccountInquiry = !independentSemanticQuestion",
    ):
        assert token in progress


def test_human_confirmed_knowledge_supports_only_strong_scoped_paraphrases():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    selection = service[
        service.index("var manualSimilar ="):
        service.index("var best = manualExact")
    ]
    assert "IsStrongExplicitHumanConfirmationSimilarMatch(x, query)" in selection
    assert "allProductionMatches" in selection
    direct_decision = service[
        service.index("decision.CanDirectReply ="):
        service.index("decision.SelectedMatch =")
    ]
    assert "approvedExact || approvedSimilar ||" in direct_decision
    helper = service[
        service.index("private static bool IsStrongExplicitHumanConfirmationSimilarMatch"):
        service.index("private static bool IsStrongAutoPublishedHumanEvidenceSimilarMatch")
    ]
    assert "IsExplicitHumanConfirmationSource(sourceType)" in helper
    assert "manual_reviewed_direct" in helper
    assert "match.Score < 0.84" in helper
    assert "match.AliasScore < 0.55" in helper
    assert "match.PredicateScore < 0.99" in helper
    assert "match.IntentScore < 0.99" in helper
    assert "match.ConfidenceScore < 0.82" in helper
    assert "HasSafeResolvedScopeForSimilarDirect(query)" in helper


def test_safety_checks_use_the_current_buyer_turn_not_context_expansion():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    direct = service[
        service.index("private static bool IsSafeStandaloneLocalDirect"):
        service.index("private static bool HasResolvedContextScope")
    ]
    reason = service[
        service.index("private static string GetDirectReplySafetyGateReason"):
        service.index("private static bool IsSafeCuratedImageFollowUp")
    ]
    assert "GetBuyerAuthoredQuestion(query, message)" in direct
    assert "GetBuyerAuthoredMessage(query, message)" in reason
    assert "var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);" in direct
    assert "var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);" in reason
    assert "GetBuyerAuthoredMessage(query, message)" in service
    assert "GetBuyerAuthoredMessage(query, query.Original)" in service
    assert "KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(parent, parent.Original))" in service
    assert "KnowledgeEngineV2Semantics.IsHighRisk(\n                    GetBuyerAuthoredMessage(query, message))" in service


def test_unresolved_memory_keeps_independently_grounded_semantic_paraphrases():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    helper = service[
        service.index("private static bool HasSafeIndependentQuestionForSimilarDirect"):
        service.index("private static bool IsStrongManualReviewedSimilarMatch")
    ]
    for token in (
        "string.IsNullOrWhiteSpace(query.WorkingMemoryReason)",
        "query.ProductEvidenceConflict",
        "query.ObjectEvidenceConflict",
        "query.RecallBudgetAmbiguous",
        "HasResolvedContextScope(query)",
        "string.IsNullOrWhiteSpace(query.UserOriginal)",
        "IsContextDependent(buyerMessage)",
        "KnowledgeEngineV2Semantics.Parse(buyerMessage, null)",
        "IsApplicable(record, standalone, out applicabilityReason)",
        "IsSafeUnscopedSemanticAnswer(standalone, buyerMessage, record)",
    ):
        assert token in helper
    assert service.count("&& !HasSafeIndependentQuestionForSimilarDirect(query, match.Record)") == 3


def test_selected_row_policy_bulk_edit_never_widens_to_full_filter():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "SelectionMode = DataGridSelectionMode.Extended" in ui
    assert "selectedBulkMenuItem.Click += delegate { BulkEditCurrentResults(true); };" in ui
    assert "BulkEditCurrentResults(false);" in ui
    assert "scope = _grid.SelectedItems.OfType<KnowledgeV2Record>().Where(x => _view.Contains(x));" in ui
    assert "当前筛选列表中明确选中的行" in ui
    assert "if (targetRecords.Count == 0)" in ui
    assert "var expected = targetRecords.ToDictionary(x => x.Id," in ui
    assert "warningsByRecord = targetRecords.Select" in ui
    assert "TryUpdateEditorRecordPolicies(_seller, expected, nextPolicy)" in ui

def test_shop_strategy_editor_is_shop_scoped_and_revision_safe():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert 'SetAutomationId(strategyButton, "KnowledgeV2.Records.ShopStrategy")' in ui
    assert 'KnowledgeEngineV2Repository.LoadStrategyRulesForManagement(_seller)' in ui
    assert 'rule.Enabled' in ui
    assert 'enabled.IsChecked == true' in ui
    assert 'scope.SelectedIndex = 0' in ui
    assert 'if (selectedRule == null)' in ui
    assert 'bool creatingNew = true' in ui
    assert 'var rule = creatingNew ? null' in ui
    assert 'creatingNew = selectedRule == null' in ui
    assert 'KnowledgeEngineV2Repository.TrySaveStrategyRule(' in ui
    assert 'expectedRevision,' in ui
    assert 'operatorRef.Text.Trim()' in ui
    assert 'IsThreeState = true' in ui
    assert 'AllowSemanticMatch = semantic.IsChecked' in ui
    assert 'AllowContextInheritance = context.IsChecked' in ui
    assert 'AllowAutoDirectReply = autoReply.IsChecked' in ui
    assert 'RequireManualReview = manual.IsChecked' in ui
    assert '策略版本已变化，请重新加载后再保存' in repository

def test_resolved_policy_gates_ai_context_and_contextual_evidence_but_not_conflict_witnesses():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out reason)" in public
    assert "KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out policyReason)" in public
    conflict_start = semantics.index("internal static bool IsApplicableForConflict")
    conflict_end = semantics.index("private static bool IsApplicableCore", conflict_start)
    conflict_body = semantics[conflict_start:conflict_end]
    assert "IsApplicableCore(record, query, false, out reason)" in conflict_body
    assert "AllowsAutomaticUse" not in conflict_body
