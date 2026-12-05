"""Workflow learning may auto-publish only after exact-shop evidence and action validation."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LEARNING = "src/Bot/ChromeNs/ConversationSessionLearningService.cs"
POLICY = "src/Bot/ChromeNs/ShopReceptionPolicy.cs"

def text(p):
    return (ROOT / p).read_text(encoding="utf-8-sig")

def test_five_minute_learning_keeps_original_timing_and_auto_publishes_verified_flows():
    source = text(LEARNING)
    finalize = source[
        source.index("private static async Task FinalizeAsync"):
        source.index("private static async Task<JObject> AnalyzeAsync")
    ]
    assert "TimeSpan.FromMinutes(InactivityMinutes)" in source
    assert '["workflow_proposals"]' in source
    assert '"workflow_proposals"' in source or r'\\"workflow_proposals\\"' in source
    assert "SerializeSuggestionsWithWorkflowReview(" in source
    assert "RequiresWorkflowReview(suggestion)" in source
    assert "未写入生产知识库" in source
    assert '"auto_published"' in source
    assert "ReceptionWorkflowAgentService.PublishProposals(" in finalize
    assert "receptionWorkflowPublished" in finalize
    assert "ApplyVerifiedCorpusNewKnowledge(" in finalize
    assert "ApplyVerifiedCorpusCorrections(" in finalize
    assert "RequiresWorkflowReview(suggestion)" in finalize
    assert "ReviewedKnowledgeLearningService.ApplyReviewedKnowledge(" not in source


def test_workflow_candidates_require_real_evidence_and_are_not_general_answers():
    agent = text("src/Bot/ChromeNs/ReceptionWorkflowAgentService.cs")
    assert 'confidence < 0.90' in agent
    assert '"buyer_message"' in agent
    assert '"manual_correction"' in agent
    assert '"order_snapshot"' in agent
    assert 'replyEvidence.Kind != "manual_correction"' in agent
    assert '"WAIT", "ASK_EVIDENCE", "HANDOFF", "REPLY"' in agent
    assert 'UnsafeReplyText.IsMatch(replyTemplate)' in agent
    assert "var boundedProposals = proposals.Take(4).ToList();" in agent
    assert "var proposal = token as JObject;" in agent
def test_merchant_scoped_state_is_short_lived_and_privacy_minimized():
    policy = text(POLICY)
    assert "GetRecentStage(string seller, string buyer)" in policy
    assert "BuyerHash = HashBuyer(seller, buyer)" in policy
    assert "AtUtc > DateTime.UtcNow.AddHours(-2)" in policy
    assert '"awaiting_binding_proof"' in policy
    assert '"awaiting_order_review"' in policy
    assert "ResolveShopForSeller(seller)" in policy
    audit_path = policy[policy.index("private static string AuditPath(bool legacy)"):policy.index("private static string ExistingAuditPath()")]
    assert 'return Path.Combine(directory, legacy' in audit_path
    assert '? "kugou-reception-decisions.json"' in audit_path
    assert ': "shop-reception-decisions.json"' in audit_path
    assert 'Path.Combine(directory, "kugou-reception-decisions.json")' not in policy

def test_order_photo_wait_only_advances_after_confirmed_delivery():
    policy = text(POLICY)
    order = text("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "ObserveDeliveredOrderInstruction(" in policy
    assert "string seller, string buyer, string text, string shopKey" in policy
    assert "verified_order_photo_instruction_delivered" in policy
    assert "GetRecentStage(seller, buyer)" in policy
    assert order.count("ShopReceptionPolicy.ObserveDeliveredOrderInstruction(plan.Seller, plan.Buyer, text, plan.ShopKey);") == 2
    assert order.index("if (sent)") < order.index(
        "ShopReceptionPolicy.ObserveDeliveredOrderInstruction(plan.Seller, plan.Buyer, text, plan.ShopKey);"
    )
    assert "RemoteSellerEchoVerification.Delivered" in order

def test_ai_and_observed_human_learning_cannot_publish_store_policy():
    learn = text("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    policy = text(POLICY)
    assert "RequiresManualKnowledgeReview(string seller, string question, string answer)" in policy
    session = text(LEARNING)
    assert "ShopReceptionPolicy.Applies(session.Seller)" in session
    assert "RequiresWorkflowReview(suggestion)" in session
    assert "HasVerifiedCorrectionTranscript(candidate, turns, cards)" in session
    assert "TryCreateVerifiedSessionKnowledge(" in session
    assert "BotFeatureStore.SaveKnowledgeBase" not in learn

def test_knowledge_center_exposes_scoped_read_only_audit():
    ui = text("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    audit = text("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    build = text("src/Directory.Build.targets")
    assert 'new KnowledgeV2HubTab("接待决策", "接待决策记录", () => new KnowledgeV2ReceptionAuditPage(_seller, _shopKey))' in ui
    assert "ShopReceptionPolicy.GetAuditJson(_seller)" in audit
    assert "IsReadOnly = true" in audit
    assert "导出脱敏JSON" in audit
    assert "KnowledgeV2ReceptionAuditPage.cs" in build

def test_shop_rule_editor_is_validated_versioned_and_reversible():
    rules = text("src/Bot/ChromeNs/ShopReceptionConfigService.cs")
    ui = text("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    nav = text("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    target = text("src/Directory.Build.targets")
    assert "qnbot.shop.reception-rules.v3" in rules
    assert 'obj.Value<bool?>("manual_review_required") != true' in rules
    assert 'obj.Value<bool?>("automatic_recharge_enabled") != false' in rules
    assert "IsHttpsUrl" in rules
    assert "guide_url" in rules
    assert "product_ids" in rules
    assert "quarantine_knowledge_ids" in rules
    assert "visual_rules" in rules
    assert "CrossProcessAtomicStateFile.WriteAllTextAtomic(" in rules
    assert ".backup." in rules
    assert "RestoreLatestBackup(" in rules
    assert "ShopReceptionPolicy.ResolveShopForSeller(seller)" in rules
    assert 'new KnowledgeV2HubTab("Agent 自动接待", "Agent 自动接待", () => new KnowledgeV2ReceptionRulesPage(_seller, _shopKey))' in nav
    assert "ShopReceptionConfigService.SaveJson(_seller, _editor.Text, _expectedFingerprint)" in ui
    assert "ShopReceptionConfigService.RestoreLatestBackup(_seller, _expectedFingerprint)" in ui
    assert "ComputeFingerprint(_editor.Text)" in ui
    assert "internal static string ComputeFingerprint(string raw)" in rules
    assert "接待规则已被其他窗口或设备修改" in rules
    save = rules.split("public static string SaveJson(string seller, string raw, string expectedFingerprint)", 1)[1].split(
        "public static string RestoreLatestBackup(string seller)", 1
    )[0]
    assert save.index("currentFingerprint") < save.index('File.Copy(path, backup, false)')
    restore = rules.split("public static string RestoreLatestBackup(string seller, string expectedFingerprint)", 1)[1]
    assert restore.index("ComputeFingerprint(current)") < restore.index("var backups =")
    assert "ShopReceptionConfigService.cs" in target
    assert "KnowledgeV2ReceptionRulesPage.cs" in target

def test_optional_guidance_flags_never_disable_critical_safety():
    policy = text(POLICY)
    chat = text("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "EnablePhoneWait" in policy
    assert "EnableAutoGuidance" in policy
    assert "ShopReceptionConfigService.GetConfig(seller).EnablePhoneWait" in chat
    assert "ShopReceptionPolicy.BlockOutgoing(" in chat
    assert "ShopReceptionPolicy.IsQuarantined" in text(
        "src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs"
    )



def test_private_profile_migration_is_explicit_and_never_auto_enables_old_store_policy():
    rules = text("src/Bot/ChromeNs/ShopReceptionConfigService.cs")
    ui = text("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    assert "MigrateLegacyV1" in rules
    assert 'migrated["notes"]' in rules
    assert '["enabled"] = false' in rules
    assert "专属接待保持关闭" in ui
    assert "Agent 自动学习和接待不依赖这里的商品白名单" in ui
    assert "适用商品 ID" in ui
    assert "ShopKey" in ui

def test_reception_rule_visual_conditions_are_editable_without_handwritten_json():
    ui = text("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    rules = text("src/Bot/ChromeNs/ShopReceptionConfigService.cs")
    for label in [
        "新增图片规则",
        "删除当前规则",
        "必须同时满足的线索",
        "正向证据组合",
        "至少命中一项的线索",
        "禁止命中的线索",
        "符合规则时的回复内容",
        "适用阶段 / 场景",
    ]:
        assert label in ui
    assert "private void AddVisualRule()" in ui
    assert "private void DeleteVisualRule()" in ui
    assert "private void CommitVisualRuleEditor()" in ui
    assert 'document["visual_rules"] = _visualRuleCatalog' in ui
    assert "all_cue_groups" in ui and "positive_cue_groups" in ui
    assert "none_positive_cues" in ui
    assert "ValidateVisualRule" in rules

