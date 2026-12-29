"""Regressions for per-Qianniu-message Bot source identity."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_echo_link_uses_transport_identity_before_answer_similarity():
    history = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    method = history.split("public static string RecordBotEcho(", 1)[1].split(
        "public static string BuildBotEchoEntityId(", 1
    )[0]
    assert "internal sealed class BotReplyEchoLinkEntity" in history
    assert "EchoId text primary key not null" in history
    assert "IX_BotReplyEchoLink_Record" in history
    assert "var echoId = BuildBotEchoEntityId(shopKey, seller, buyer, messageKey, sentAt, answer, configuredSuffix);" in method
    assert "x => x.EchoId == echoId" in method
    assert "string.Equals(x.EntityId, originalId, StringComparison.Ordinal)" in method
    assert method.index("var match = candidates.FirstOrDefault") < method.index(
        "if (match == null && existingLink == null)"
    )
    assert 'x.EntityId.StartsWith("bot-echo-", StringComparison.Ordinal)' in method
    assert "var candidateRecordId = candidate.Row.EntityId;" in method
    assert "x => x.RecordId == candidateRecordId" in method
    assert "if (claimed != null) continue;" in method
    assert "DbHelper.Db.SaveOneRecord(new BotReplyEchoLinkEntity" in method
    assert "RecordId = match.EntityId" in method
    assert "var id = echoId;" in method


def test_orphaned_echo_links_are_collected_with_history():
    history = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    assert "delete from BotReplyEchoLinkEntity where RecordId not in " in history


def test_manual_correction_does_not_bleed_into_other_messages():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    manager = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    history = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    assert "ResolveShopKeyForConversation(seller, buyerIdentity), seller, botEchoRecordId" in mirror
    assert "GetManualSource(shopId, seller, sourceRecordId)" in mirror
    assert "UpdateAnswerSource(\n                    shopId, seller, sourceRecordId, edited)" in mirror
    assert "BotConversationHistoryStore.UpdateAnswerSource(" in manager
    assert "_shopKey, _seller, _selectedSource.EntityId, source" in manager
    assert "KnowledgeLearningService.OverrideAnswerSource(" not in mirror
    assert "KnowledgeLearningService.OverrideAnswerSource(" not in manager
    assert "KnowledgeLearningService.RegisterAnswerSource(" not in mirror
    assert "OriginalSource = row.AnswerSource" in history

def test_new_echo_rows_also_persist_transport_links_and_echo_writes_are_serialized():
    history = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    method = history.split("public static string RecordBotEcho(", 1)[1].split(
        "public static string BuildBotEchoEntityId(", 1
    )[0]
    assert "lock (DbSync)" in method
    assert method.index("lock (DbSync)") < method.index("x => x.EchoId == echoId")
    new_row = method.split("QueueSave(new BotConversationHistoryEntity", 1)[1]
    assert "DbHelper.Db.SaveOneRecord(new BotReplyEchoLinkEntity" in new_row
    assert "EchoId = echoId" in new_row
    assert "RecordId = id" in new_row
    assert "ShopKey = shopKey" in new_row
    assert "Seller = seller" in new_row
    assert "Buyer = buyer" in new_row


def test_reply_source_list_shows_millisecond_precision_for_distinct_events():
    manager = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    assert 'time.ToString("yyyy-MM-dd HH:mm:ss.fff")' in manager
