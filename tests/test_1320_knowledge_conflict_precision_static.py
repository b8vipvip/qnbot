from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(rel: str) -> str:
    return (ROOT / rel).read_text(encoding="utf-8-sig")


def test_v2_conflict_detection_requires_same_question_and_incompatible_claims():
    text = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "IsMeaningfulConflictPair(best.Record, second.Record)" in text
    assert "IsMeaningfulConflictPair(records[i], records[j])" in text
    assert "KnowledgeEngineV2Semantics.TextSimilarity(left.Title, right.Title)" in text
    assert "questionSimilarity < 0.72" in text
    assert "AnswersEquivalent(left.Answer, right.Answer)" in text
    assert "leftDirection != 0 && rightDirection != 0" in text
    assert "questionSimilarity >= 0.86" in text
    assert "leftDirection < 0 || rightDirection < 0" in text


def test_same_fact_key_different_procedures_are_not_automatically_conflicts():
    text = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    old = "return !AnswersEquivalent(best.Record.Answer, second.Record.Answer);"
    assert old not in text
    assert "FactKey intentionally groups a broad business scope for retrieval" in text
    assert "same buyer question" in text
    assert "different" in text
    assert "同一明确业务问题存在相互矛盾的生产知识" in text

def test_conflict_resolution_keeps_nonconflicting_neighbors_and_numeric_questions_distinct():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "IsMeaningfulConflictPair(selected, x)" in public
    assert "foreach (var record in conflicting)" in public
    assert "ExactQuestionMatches(a, b)" in index
    exact_question = index.split("private static bool ExactQuestionMatches(", 1)[1].split("private static", 1)[0]
    assert "HasExplicitSemanticFrame(left)" in exact_question
    assert "HasExplicitSemanticFrame(right)" in exact_question
    assert "if (!SameAnswerNumbers(left.Title, right.Title)) return false;" in index
    assert "HasCompatibleQuestionNumbers(match.Record, query)" in public
    assert "SameAnswerNumbers(aliasQuestion, x)" in index
    assert "ExactQuestionMatches(a, GetBuyerAuthoredQuestion(query, query.Original))" in public

def test_working_memory_resets_on_standalone_or_expired_turn_and_never_shares_empty_buyer():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "var memoryExpired = lastObservedAt < now.AddMinutes(-45)" in index
    assert "if (!query.ContextDependent || memoryExpired)" in index
    assert 'current.Predicate = query.Predicate ?? "general"' in index
    assert "current.Entities = (query.Entities ?? new List<string>()).OrderByDescending(KnowledgeEngineV2Semantics.IsProductEntity).Take(10).ToList()" in index
    assert "if (string.IsNullOrWhiteSpace(buyer)) return null;" in index
    assert "if (!sandbox && message.Length > 0)" in public

def test_exact_overflow_prioritizes_compatible_numbers_before_record_id():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    exact = index.split("var applicableExact =", 1)[1].split("var exactIds =", 1)[0]
    assert "HasCompatibleQuestionNumbers(snapshot.Records[i], query)" in exact
    assert exact.index("HasCompatibleQuestionNumbers") < exact.index("ThenBy(i => snapshot.Records[i].Id")
    assert "applicableExact.Take(exactReserve)" in index


def test_equal_score_ranking_has_stable_record_id_tiebreak():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    rank = public.split("rankedMatches = candidates.Select", 1)[1].split(".ToList();", 1)[0]
    assert "ThenByDescending(x => x.ConfidenceScore)" in rank
    assert "ThenBy(x => x.Record.Id, StringComparer.Ordinal)" in rank
    assert public.count("ThenBy(x => x.Record.Id, StringComparer.Ordinal)") >= 5
