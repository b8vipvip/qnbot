"""Every confirmed physical Bot text send gets an independent durable server trace."""
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_confirmed_watchdog_ledger_is_the_durable_outbox():
    s = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "ReplyTraceUploaded integer not null default 0" in s
    assert "where Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0 and PhysicalAttemptStarted<>0" in s
    assert "where ShopKey=? and Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0" in s
    assert "(Delivered=0 or ReplyTraceUploaded<>0)" in s
    assert "set ReplyTraceUploaded=1 where ShopKey=? and Id=?" in s
    confirm = s.split("public static bool ConfirmDelivery", 1)[1].split("public static bool IsKnownBotAnswer", 1)[0]
    assert confirm.index("PersistTerminal(pending, true)") < confirm.index("Pending.TryRemove(pair.Key, out removed)")
    assert "SchedulePendingPersistenceRetry(pending)" in confirm

def test_offline_and_restart_replay_uses_stable_ids_not_text_dedup():
    s = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    assert "ReadUnuploadedReplyShops()" in s
    assert "ReadUnuploadedReplies(state.Shop.ShopKey, 100)" in s
    assert 'EventId = "bot-send-" + row.Id + "-" + i' in s
    assert 'TraceId = "bot-send-" + row.Id' in s
    assert 'Stage = i == 0 ? "bot_reply_sent" : "bot_reply_content_part"' in s
    assert 'Status = i == 0 ? "success" : "detail"' in s
    assert "batch.Concat(durableEvents).Select(ToJson)" in s
    assert s.index("if (!response.IsSuccessStatusCode)") < s.index("AcknowledgeReplyTraces(state.Shop.ShopKey, durableIds)")
    assert 'acknowledgement.Value<string>("shop_key")' in s
    assert "char.IsHighSurrogate" in s

def test_order_segments_preserve_source_and_manual_commands_are_not_bot_sends():
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "plan.ShopKey, plan.Seller, plan.Buyer, BuildPlanQuestion(plan), resolution.Source" in order
    assert "SendDeliveryWatchdog.ConfirmDelivery(plan.Seller, plan.Buyer, text, plan.ShopKey)" in order
    assert "Web控制台人工回复" in read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "企业微信人工回复" in read("src/Bot/ChromeNs/WeComAppBridgeClient.cs")
    assert "IsOperatorSource(pending.Source) ? 1 : 0" in read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")

def test_control_plane_supports_new_stages_and_preserves_multiline_reply_text():
    s = read("services/api-control-plane/message_processing_traces.py")
    assert 'if event.stage in ("bot_reply_sent", "bot_reply_content_part")' in s
    assert "INSERT OR IGNORE" in s
    js = read("services/api-control-plane/static/message-traces.js")
    assert 'bot_reply_sent:"Bot实际发送回复"' in js
    assert "white-space:pre-wrap;overflow-wrap:anywhere" in js
