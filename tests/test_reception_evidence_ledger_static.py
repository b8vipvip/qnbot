"""Regression coverage for the generic, non-authoritative reception evidence ledger."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
def source(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_event_ledger_is_shop_scoped_atomic_and_deduplicated():
    code=source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in code
    assert "ShopSettingsScope.Current" not in code
    assert 'Path.Combine(parent, "reception-evidence-ledger.json")' in code
    assert "CrossProcessAtomicStateFile.Acquire" in code
    assert "WriteAllTextAtomic" in code
    assert "records.Any(x => x != null && x.Id == id)" in code
    assert "KeepDays = 7" in code
    assert "MaxRows = 500" in code
    assert "return;" in code

def test_evidence_has_no_raw_account_or_photo_data_and_no_fulfillment_authority():
    code=source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    assert "Digest(shopKey + " in code
    assert "EvidenceDigest = sourceHash" in code
    assert "SourceMessageKey = sourceKey" in code
    assert "ProductKey = Digest(productId ?? " in code
    assert "SkuKey = Digest(sku ?? " in code
    assert "authority" in code.lower()
    assert "SendTextWithRetryAsync(" not in code
    assert "Charge(" not in code
    assert "Refund(" not in code
    assert "raw OCR" in code

def test_order_delivery_and_vision_analysis_are_written_only_as_observations():
    instruction=source("src/Bot/ChromeNs/ShopReceptionPolicy.cs")
    vision=source("src/Bot/ChromeNs/VisionRequestService.cs")
    assert "ReceptionEvidenceLedger.RecordDeliveredEvidenceRequest(shopKey, seller, buyer, text)" in instruction
    assert "ReceptionEvidenceLedger.RecordVisionObservation(" in vision
    assert "task.ShopId, task.SellerNick, task.BuyerNick, task.MessageKey," in vision
    assert "result.VisualSummary, result.LocalOcrConfidence, false" in vision
    assert "vision_observation_only" in source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")

def test_followup_uses_original_image_identity_without_raw_chat_storage():
    ledger=source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    followup=source("src/Bot/ChromeNs/VisionFollowUpContextPipeline.cs")
    assert "RecordImageFollowUp(" in ledger
    assert '"image_followup", "linked_to_prior_image"' in ledger
    assert "ReceptionEvidenceLedger.RecordImageFollowUp(" in followup
    assert "burst.ShopKey, burst.SellerNick, burst.BuyerNick, recent.Item.MessageKey, question" in followup



def test_evidence_audit_read_failure_is_not_misreported_as_an_empty_ledger():
    code = source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    audit = code[
        code.index("internal static string GetAuditJson"):
        code.index("\n    }\n}")
    ]
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    refresh = page[
        page.index("public void RefreshView()"):
        page.index("private void ExportAudit()")
    ]

    assert "ReadAllTextShared(file, 2, 30, out error)" in audit
    assert "throw new IOException(" in audit
    assert "return string.IsNullOrWhiteSpace(raw) ? \"[]\" : raw;" in audit
    assert "catch (Exception ex)" not in audit
    assert "GetAuditJson(_seller, _shopKey)" in refresh
    assert "if (t.IsFaulted)" in refresh
    assert '_status.Text = "读取失败：" + t.Exception.GetBaseException().Message;' in refresh



def test_evidence_ledger_requires_stable_seller_identity_and_nonempty_shopkey():
    code = source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    path = code[
        code.index("private static string PathForShopKey"):
        code.index("/// <summary>", code.index("private static string PathForShopKey"))
    ]

    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in path
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in path
    assert "!shop.HasStableSellerId" in path
    assert "拒绝证据写入" in path



def test_evidence_ledger_never_persists_non_finite_confidence():
    code = source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    normalizer = code[
        code.index("private static double NormalizeConfidence"):
        code.index("private static string PathForShopKey")
    ]
    append = code[
        code.index("private static void Append"):
        code.index("internal static void RecordDeliveredEvidenceRequest")
    ]

    assert "double.IsNaN(confidence)" in normalizer
    assert "double.IsInfinity(confidence)" in normalizer
    assert "Confidence = NormalizeConfidence(confidence)" in append


def test_evidence_dedup_identity_includes_state_transition_fields():
    code = source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    append = code[
        code.index("private static void Append"):
        code.index("internal static void RecordDeliveredEvidenceRequest")
    ]

    # The same image/message may first be analyzed and later withdrawn. Those are
    # separate evidence events even when the source message and visual digest match.
    assert '"|" + (observation ?? "")' in append
    assert '"|" + (stage ?? "")' in append
    assert '"|" + (authority ?? "")' in append
    assert 'withdrawn ? "withdrawn_image_seen" : "image_analyzed"' in code
    assert "records.Any(x => x != null && x.Id == id)" in append

def test_reception_audit_is_rendered_as_human_readable_rows_not_raw_json():
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert "ObservableCollection<ReceptionAuditViewRow>" in page
    assert "new DataGrid" in page
    assert 'Header = "决策 / 观察"' in page
    assert 'Header = "阶段 / 结果"' in page
    assert "ParseDecisionRow" in page
    assert "ParseEvidenceRow" in page
    assert "FriendlyDecision" in page
    assert "FriendlyObservation" in page
    assert "匿名买家引用" in page
    assert "仅视觉观察，不是履约证明" in page
    assert "_output = new TextBox" not in page
    assert "IsReadOnly = true" in page


def test_reception_audit_switches_rule_column_label_for_evidence_confidence():
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert '_grid.Columns[4].Header = viewMode == 0 ? "规则编号"' in page
    assert ': viewMode == 1 ? "识别可信度" : "处理结果";' in page

def test_reception_audit_exposes_shop_scoped_conditional_advice_evidence_view():
    service = source("src/Bot/ChromeNs/ConditionalBusinessAdviceService.cs")
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert "GetDiagnosticEventsJson(string shopKey)" in service
    assert 'RuntimeAcceptanceDiagnosticRef("shop", shopKey)' in service
    assert 'RuntimeAcceptanceDiagnosticRef("knowledge", knowledgeId)' in service
    assert 'RuntimeAcceptanceDiagnosticRef("product", productId)' in service
    assert 'RuntimeAcceptanceDiagnosticRef("sku", skuText)' in service
    assert 'Content = "条件性建议证据", Tag = 2' in page
    assert "viewModeSelector.SelectionChanged" in page
    assert "Interlocked.Increment(ref _loadGeneration)" in page
    assert "ParseConditionalAdviceRow(token)" in page
    assert "Knowledge V2 知识引用：" in page
    assert "图片知识引用：" in page
    assert "条件性建议证据 · " in page


def test_conditional_advice_audit_links_the_ocr_digest_without_persisting_raw_ocr():
    service = source("src/Bot/ChromeNs/ConditionalBusinessAdviceService.cs")
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert 'RuntimeAcceptanceDiagnosticRef("image-ocr", ocrText)' in service
    assert "evidence.ImageOcrText" in service
    assert 'row["OcrRef"]' in page
    assert "OCR 匿名摘要引用：" in page




def test_every_reception_evidence_entry_point_carries_exact_shopkey():
    ledger = source("src/Bot/ChromeNs/ReceptionEvidenceLedger.cs")
    policy = source("src/Bot/ChromeNs/ShopReceptionPolicy.cs")
    vision = source("src/Bot/ChromeNs/VisionRequestService.cs")
    followup = source("src/Bot/ChromeNs/VisionFollowUpContextPipeline.cs")
    order = source("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")

    assert "PathForShopKey(string seller, string shopKey)" in ledger
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in ledger
    assert "string.Equals(shop.SellerNick, seller, StringComparison.OrdinalIgnoreCase)" in ledger
    assert "PathForSeller(" not in ledger
    assert "RecordDeliveredEvidenceRequest(shopKey, seller, buyer, text)" in policy
    assert "ObserveDeliveredOrderInstruction(plan.Seller, plan.Buyer, text, plan.ShopKey)" in order
    assert "task.ShopId, task.SellerNick, task.BuyerNick, task.MessageKey" in vision
    assert "burst.ShopKey, burst.SellerNick, burst.BuyerNick, recent.Item.MessageKey" in followup
    assert page.count("ReceptionEvidenceLedger.GetAuditJson(_seller, _shopKey)") == 2


def test_vision_request_service_validates_exact_canonical_shop_id():
    vision = source("src/Bot/ChromeNs/VisionRequestService.cs")
    assert "ResolveRuntimeByShopId" in vision
    assert "shop.ShopKey" not in vision
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in vision
    assert "string.Equals(shop.ShopId, burst.ShopKey, StringComparison.Ordinal)" in vision
