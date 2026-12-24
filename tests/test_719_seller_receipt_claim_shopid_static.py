from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_seller_receipt_claim_hashes_canonical_shop_id_not_access_key():
    source = (ROOT / "src/Bot/ChromeNs/SellerReceiptClaimStore.cs").read_text(encoding="utf-8-sig")
    assert "TryClaim(string shopId, string conversationKey," in source
    assert "IsValidKey(shopId)" in source
    assert "writer.Write(shopId);" in source
    assert "writer.Write(conversationKey);" in source
    assert "writer.Write(canonicalReceiptId);" in source
    assert "shopKey" not in source


def test_receipt_claim_remains_evidence_ownership_not_delivery_authority():
    source = (ROOT / "src/Bot/ChromeNs/SellerReceiptClaimStore.cs").read_text(encoding="utf-8-sig")
    assert "A receipt claim is ownership of evidence, not delivery or permission to resend." in source
    assert "BEGIN IMMEDIATE" in source
    assert "PRAGMA synchronous=FULL" in source
    assert "OwnedByAnotherAttempt" in source
