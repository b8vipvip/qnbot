"""Buyer message context menu offers a reviewed direct answer, not a send action."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


MIRROR = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
EDITOR = read("src/Bot/AssistWindow/Widget/Robot/ConversationEditWindow.cs")
KNOWLEDGE = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")


def test_buyer_only_context_action_preserves_copy_and_seller_bot_menus():
    assert 'BuildMessageMirrorBotContextMenu(botAction, turn, seller, buyerIdentity, buyer,' in MIRROR
    assert ': BuildCopyOnlyContextMenu(messageText, bubble);' in MIRROR
    assert 'if (!isSeller' in MIRROR
    assert 'string.Equals(turn.Role, "user", StringComparison.Ordinal)' in MIRROR
    assert '&& !turn.Withdrawn' in MIRROR
    assert '&& !string.IsNullOrWhiteSpace(turn.Text)' in MIRROR
    assert 'BuildMessageMirrorBuyerContextMenu(' in MIRROR
    assert 'var menu = BuildCopyOnlyContextMenu(question, placementTarget);' in MIRROR
    assert 'var add = new MenuItem { Header = "添加直答消息" };' in MIRROR
    assert 'menu.Items.Add(add);' in MIRROR


def test_confirmed_operator_answer_is_saved_to_scoped_v2_knowledge():
    assert 'new ConversationEditWindow(question, string.Empty, true)' in MIRROR
    assert 'if (editor.ShowDialog() != true)' in MIRROR
    assert 'if (editor.RequiresKnowledgeEditor)' in MIRROR
    assert 'KnowledgeV2RecordsPage.OpenReviewedDirectAnswerEditor(' in MIRROR
    assert 'var approvedQuestion = editor.EditedQuestion;' in MIRROR
    assert 'var approvedAnswer = editor.EditedAnswer;' in MIRROR
    assert 'Task.Run(() =>' in MIRROR
    assert 'KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(' in MIRROR
    assert 'seller, approvedQuestion, approvedAnswer, sourceMessageId,' in MIRROR
    assert 'out status, out savedId' in MIRROR
    assert 'private bool _buyerDirectAnswerSaveInProgress;' in MIRROR
    assert 'finally' in MIRROR
    assert '_buyerDirectAnswerSaveInProgress = false;' in MIRROR
    assert 'nothing is sent to Qianniu.' in MIRROR


def test_dialog_requires_complete_question_and_answer_before_save():
    assert 'bool addDirectAnswer = false' in EDITOR
    assert 'Title = addDirectAnswer ? "添加直答消息" : "修改答案";' in EDITOR
    assert 'Content = addDirectAnswer ? "保存直答" : "保存修改"' in EDITOR
    assert 'string.IsNullOrWhiteSpace(EditedAnswer)' in EDITOR
    assert 'string.IsNullOrWhiteSpace(EditedQuestion)' in EDITOR
    assert 'parsed.ContextDependent' in EDITOR
    assert 'string.IsNullOrWhiteSpace(parsed.Subject)' in EDITOR
    assert 'public bool RequiresKnowledgeEditor { get; private set; }' in EDITOR
    assert 'RequiresKnowledgeEditor = true;' in EDITOR
    assert '人工最高优先直答范围' not in EDITOR
    assert '禁止设置自动直答' in EDITOR
    assert 'public bool RequiresKnowledgeEditor { get; private set; }' in EDITOR
    assert 'RequiresKnowledgeEditor = true;' in EDITOR
    assert 'DialogResult = false;' in EDITOR
    assert 'IsHighRisk(EditedQuestion)' in EDITOR


def test_existing_reviewed_answer_path_is_durable_deduplicated_and_immediate():
    assert 'Exact-title duplicates are updated instead of creating competing facts' in KNOWLEDGE
    assert 'KnowledgeEngineV2Semantics.Compact(x.Title)' in KNOWLEDGE
    assert 'record.SourceType = "manual_reviewed_direct";' in KNOWLEDGE
    assert "AppendAtomicProjectionWrites(writes, record, revision)" in KNOWLEDGE
    assert "SaveRecordsInTransaction(writes)" in KNOWLEDGE
    assert "MirrorOneToLegacy" not in KNOWLEDGE
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record);" in KNOWLEDGE


def test_incomplete_direct_answer_opens_full_scoped_knowledge_editor():
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "OpenReviewedDirectAnswerEditor(" in records
    assert 'page.ShowEditorWindow(record, "完善直答知识 · 设置适用条件");' in records
    assert "record.Conditions" in records
    assert "record.RequiredContext" in records
    assert "record.Policy" in records
    assert 'Title = (question ?? string.Empty).Trim()' in records
    assert 'Answer = (answer ?? string.Empty).Trim()' in records
    assert 'ShortAnswer = (answer ?? string.Empty).Trim()' in records
    assert 'SourceType = "manual_reviewed_direct"' in records
    assert 'string.IsNullOrWhiteSpace(seller)' in records
    assert 'page._editorRevisionSource = "manual-direct:"' in records
    assert 'page._requireDirectAnswerScopeCompletion = true;' in records
    assert 'TrySaveEditorRecord(_seller, record, expectedFingerprint, _editorRevisionSource)' in records
    assert 'page._editorRevisionSource = "manual-direct:"' in records
    assert "page._requireDirectAnswerScopeCompletion = true;" in records
    assert "直答适用范围未完成" in records
    assert "record.Conditions.Count == 0" in records
    assert "record.RequiredContext.Count == 0" in records
    assert "record.ProductIds.Count == 0" in records

    save_start = records.index("private void SaveCurrent()")
    save_end = records.index("private void ", save_start + len("private void SaveCurrent()"))
    save = records[save_start:save_end]
    assert "_requireDirectAnswerScopeCompletion" in save
    assert "KnowledgeEngineV2Semantics.IsHighRisk(record.Title)" in save
    assert "KnowledgeEngineV2Semantics.IsHighRisk(record.Answer)" in save
    assert '"禁止设置自动直答"' in save
