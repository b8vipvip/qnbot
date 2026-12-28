from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_own_account_or_qr_scan_is_classified_as_account_binding():
    source = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs").read_text(encoding="utf-8-sig")
    account_regex = source.split("private static readonly Regex AccountOwnershipQuestion", 1)[1].split(
        "private static readonly Regex RedemptionCodeQuestion", 1
    )[0]
    intent = source.split("public static string DetectIntent", 1)[1].split(
        "internal static bool IsProductVariantQuestion", 1
    )[0]
    predicate = source.split("public static string DetectPredicate", 1)[1].split(
        "public static List<string> ExtractEntities", 1
    )[0]
    entities = source.split("public static List<string> ExtractEntities", 1)[1].split(
        "public static string ResolveSubject", 1
    )[0]
    normalize = source.split("private static string NormalizeEntity", 1)[1]

    assert "自己号" in account_regex
    assert "扫码登录" in account_regex
    assert "账号.{0,6}扫码" in account_regex
    assert 'if (AccountOwnershipQuestion.IsMatch(value)) return "account_binding";' in intent
    assert 'if (AccountOwnershipQuestion.IsMatch(value)) return "account_binding";' in predicate
    assert "自己号" in entities
    assert 'string.Equals(value, "自己号", StringComparison.OrdinalIgnoreCase)) return "账号";' in normalize


def test_account_ownership_question_has_explicit_account_subject_entity():
    source = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs").read_text(encoding="utf-8-sig")
    extract = source.split("public static List<string> ExtractEntities", 1)[1].split(
        "public static string ResolveSubject", 1
    )[0]
    resolve = source.split("public static string ResolveSubject", 1)[1].split(
        "public static string NormalizeType", 1
    )[0]
    assert "自己号" in extract
    assert '"账号"' in resolve
