using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot
{
    public partial class App
    {
        private readonly object _messageProcessingTraceBootstrap =
            ChromeNs.MessageProcessingTraceService.InitializeForApp();
    }
}

namespace Bot.ChromeNs
{
    internal static class MessageProcessingTraceService
    {
        internal sealed class OutboundSource
        {
            public string ShopKey;
            public string Seller;
            public string Buyer;
            public string Question;
            public string Source;
        }

        private static readonly AsyncLocal<OutboundSource> Outbound = new AsyncLocal<OutboundSource>();

        private sealed class OutboundLease : IDisposable
        {
            private readonly OutboundSource _previous;
            public OutboundLease(OutboundSource previous) { _previous = previous; }
            public void Dispose() { Outbound.Value = _previous; }
        }

        internal static IDisposable BeginOutboundSource(string shopKey, string seller, string buyer, string question, string source)
        {
            var previous = Outbound.Value;
            Outbound.Value = new OutboundSource
            {
                ShopKey = shopKey, Seller = seller, Buyer = buyer,
                Question = question ?? string.Empty, Source = source ?? string.Empty
            };
            return new OutboundLease(previous);
        }

        internal static OutboundSource ResolveOutboundSource(string shopKey, string seller, string buyer)
        {
            var scope = Outbound.Value;
            return scope != null
                && string.Equals(scope.ShopKey, shopKey, StringComparison.Ordinal)
                && string.Equals(scope.Seller, seller, StringComparison.Ordinal)
                && string.Equals(scope.Buyer, buyer, StringComparison.Ordinal)
                ? scope : null;
        }

        internal static bool IsOperatorSource(string source)
        {
            return string.Equals(source, "Web控制台人工回复", StringComparison.Ordinal)
                || string.Equals(source, "企业微信人工回复", StringComparison.Ordinal);
        }

        private sealed class TraceItem
        {
            public string EventId;
            public string TraceId;
            public string Seller;
            public string Buyer;
            public string Stage;
            public string Status;
            public string Summary;
            public string Detail;
            public long DurationMs;
            public DateTime OccurredAt;
        }

        private sealed class ActiveTrace
        {
            public string TraceId;
            public DateTime LastAt;
            public bool Terminal;
        }

        private sealed class ShopTraceState
        {
            public ShopContext Shop;
            public readonly ConcurrentQueue<TraceItem> Pending = new ConcurrentQueue<TraceItem>();
            public int Syncing;
        }

        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ConcurrentDictionary<string, ShopTraceState> States =
            new ConcurrentDictionary<string, ShopTraceState>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, ActiveTrace> Active =
            new ConcurrentDictionary<string, ActiveTrace>(StringComparer.Ordinal);
        private const int MaxActiveTraces = 50000;
        private static Timer _timer;
        private static int _initialized;
        private static int _flushRunning;

        public static object InitializeForApp()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0) return new object();
            _timer = new Timer(_ => FlushDue(), null, 1800, 1800);
            Log.Info("消息处理链路追踪已启动：按 ShopId 异步上传到控制台。" );
            return new object();
        }

        public static void RecordQuestion(
            string seller, string buyer, string question, string shopKey = null, string turnKey = null)
        {
            Record(seller, buyer, "message_received", "processing", "已识别买家消息",
                question, 0, true, false, shopKey, turnKey);
        }

        public static void RecordGenerationStarted(
            string seller, string buyer, string question, long queueMs, string shopKey = null, string turnKey = null)
        {
            Record(seller, buyer, "answer_generation_started", "processing", "开始获取答案",
                question, queueMs, false, false, shopKey, turnKey);
        }

        public static void RecordKnowledgeDecision(
            string seller,
            string buyer,
            string summary,
            string detail,
            long durationMs,
            string shopKey = null)
        {
            Record(
                seller,
                buyer,
                "knowledge_decision",
                "processing",
                string.IsNullOrWhiteSpace(summary) ? "知识路由已完成" : summary,
                detail,
                durationMs,
                false,
                false,
                shopKey);
        }

        public static void RecordAiFallbackStarted(
            string seller, string buyer, string detail, string shopKey = null)
        {
            Record(
                seller,
                buyer,
                "ai_fallback_started",
                "processing",
                "知识未直答，已进入AI兜底",
                detail,
                0,
                false,
                false,
                shopKey);
        }

        public static void RecordAnswerReady(
            string seller,
            string buyer,
            string question,
            string answer,
            string source,
            long responseMs,
            string shopKey = null,
            string turnKey = null)
        {
            var failed = string.IsNullOrWhiteSpace(answer)
                || answer.StartsWith("错误：", StringComparison.Ordinal);
            var detail = "来源=" + Safe(source, 120)
                + (string.IsNullOrWhiteSpace(answer) ? string.Empty : "；答案=" + Safe(answer, 1200));
            Record(
                seller,
                buyer,
                "answer_ready",
                failed ? "failed" : "ready",
                failed ? "答案生成失败" : "答案已生成",
                detail,
                responseMs,
                false,
                failed,
                shopKey,
                turnKey);
        }

        public static void RecordAnswerGenerated(
            string seller,
            string buyer,
            string question,
            string answer,
            string source,
            long responseMs,
            string shopKey = null,
            string turnKey = null)
        {
            if (string.IsNullOrWhiteSpace(answer)) return;
            var detail = "问题=" + Safe(question, 300)
                + "；来源=" + Safe(source, 120)
                + "；候选答案=" + Safe(answer, 1050)
                + "；状态=尚未通过最终事实校验、相关性门禁和发送确认";
            Record(seller, buyer, "answer_generated", "generated",
                "回复候选答案已生成，等待发送前校验", detail, responseMs, false, false, shopKey, turnKey);
        }

        public static void RecordAnswerValidation(
            string seller,
            string buyer,
            string question,
            string answer,
            string status,
            string reason,
            string shopKey = null)
        {
            var normalizedStatus = string.IsNullOrWhiteSpace(status) ? "rejected" : status.Trim();
            var summary = string.Equals(normalizedStatus, "repairing", StringComparison.OrdinalIgnoreCase)
                ? "候选答案未通过事实校验，正在尝试自动修复"
                : string.Equals(normalizedStatus, "repaired", StringComparison.OrdinalIgnoreCase)
                    ? "候选答案已通过重答或安全兜底修复"
                    : "候选答案未通过事实校验，未发送";
            var detail = "问题=" + Safe(question, 260)
                + "；原因=" + Safe(reason, 420)
                + "；候选答案=" + Safe(answer, 1000);
            Record(seller, buyer, "answer_validation", normalizedStatus,
                summary, detail, 0, false, false, shopKey);
        }

        public static void RecordAnswerSuppressed(
            string seller,
            string buyer,
            string question,
            string answer,
            string reason,
            string shopKey = null)
        {
            if (string.IsNullOrWhiteSpace(answer)) return;
            var detail = "问题=" + Safe(question, 260)
                + "；原因=" + Safe(reason, 420)
                + "；候选答案=" + Safe(answer, 1000);
            Record(seller, buyer, "answer_suppressed", "suppressed",
                "候选答案已生成但未发送", detail, 0, false, false, shopKey);
        }

        public static void RecordLateAnswerDiscarded(
            string seller,
            string buyer,
            string question,
            string answer,
            string reason,
            string shopKey = null,
            string turnKey = null)
        {
            if (string.IsNullOrWhiteSpace(answer)) return;
            var detail = "问题=" + Safe(question, 260)
                + "；原因=" + Safe(reason, 420)
                + "；迟到候选答案=" + Safe(answer, 1000);
            Record(seller, buyer, "answer_late_discarded", "stale",
                "AI任务取消后仍返回结果，迟到答案未进入发送流程",
                detail, 0, false, false, shopKey, turnKey);
        }

        public static void RecordDelivery(
            string seller,
            string buyer,
            bool success,
            string detail,
            bool terminal = true,
            string shopKey = null,
            string turnKey = null)
        {
            Record(
                seller,
                buyer,
                success ? "delivery_confirmed" : "delivery_failed",
                success ? "success" : "failed",
                success ? "买家回复已确认发送" : "买家回复发送失败",
                detail,
                0,
                false,
                terminal,
                shopKey,
                turnKey);
        }

        public static void RecordManualObservation(
            string seller, string buyer, string detail, string shopKey = null)
        {
            Record(
                seller,
                buyer,
                "manual_reply_observed",
                "processing",
                "观察到人工客服回复，Bot继续处理",
                detail,
                0,
                false,
                false,
                shopKey);
        }

        // Compatibility name retained for existing callers. Human replies are observations and
        // learning evidence now; they are not terminal cancellation events.
        public static void RecordManualIntervention(
            string seller, string buyer, string detail, string shopKey = null)
        {
            RecordManualObservation(seller, buyer, detail, shopKey);
        }

        public static void RecordLearningComparison(
            string seller,
            string buyer,
            string status,
            string detail,
            bool terminalForComparison,
            string shopKey = null)
        {
            var normalizedStatus = string.IsNullOrWhiteSpace(status) ? "processing" : status.Trim();
            var summary = string.Equals(normalizedStatus, "generated_only", StringComparison.OrdinalIgnoreCase)
                ? "后台AI对照答案已生成，仅用于学习，不可发送"
                : string.Equals(normalizedStatus, "completed", StringComparison.OrdinalIgnoreCase)
                    ? "后台AI对照分析完成"
                    : string.Equals(normalizedStatus, "failed", StringComparison.OrdinalIgnoreCase)
                        ? "后台AI对照任务失败"
                        : "Bot答案与人工答案对比学习";
            Record(
                seller,
                buyer,
                "knowledge_learning_compare",
                normalizedStatus,
                summary,
                detail,
                0,
                false,
                terminalForComparison,
                shopKey);
        }

        public static void RecordCancelled(
            string seller, string buyer, string detail, string shopKey = null, string turnKey = null)
        {
            Record(
                seller,
                buyer,
                "processing_cancelled",
                "cancelled",
                "回复任务已显式取消",
                detail,
                0,
                false,
                true,
                shopKey,
                turnKey);
        }

        public static void RecordFailure(
            string seller, string buyer, string detail, string shopKey = null, string turnKey = null)
        {
            Record(
                seller,
                buyer,
                "processing_failed",
                "failed",
                "消息处理失败",
                detail,
                0,
                false,
                true,
                shopKey,
                turnKey);
        }

        private static void Record(
            string seller,
            string buyer,
            string stage,
            string status,
            string summary,
            string detail,
            long durationMs,
            bool startOrRefresh,
            bool terminal,
            string shopKey = null,
            string turnKey = null)
        {
            seller = Safe(seller, 160);
            buyer = Safe(buyer, 160);
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(buyer)) return;

            ShopContext shop;
            try
            {
                var currentShop = ShopSettingsScope.Current;
                if (!string.IsNullOrWhiteSpace(shopKey))
                {
                    var normalizedShopKey = shopKey.Trim();
                    if (currentShop != null
                        && !string.Equals(currentShop.ShopKey, normalizedShopKey, StringComparison.Ordinal))
                    {
                        Log.ErrorWithMaxCount("消息处理追踪因异步 ShopId 作用域不匹配而拒绝写入: current="
                            + MyWebSocketServer.DiagnosticRef("shop", currentShop.ShopKey)
                            + ", requested=" + MyWebSocketServer.DiagnosticRef("shop", normalizedShopKey), 20);
                        return;
                    }
                    shop = currentShop ?? ShopContextLocator.ResolveRuntimeByShopKey(normalizedShopKey);
                    if (shop == null
                        || !string.Equals(shop.ShopKey, normalizedShopKey, StringComparison.Ordinal))
                    {
                        Log.ErrorWithMaxCount("消息处理追踪无法解析精确 ShopId，拒绝写入: "
                            + MyWebSocketServer.DiagnosticRef("shop", normalizedShopKey), 20);
                        return;
                    }
                }
                else
                {
                    shop = currentShop ?? ShopContextLocator.ResolveRuntimeBySellerNick(seller);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("消息处理追踪店铺上下文解析失败: " + ex.GetType().Name, 20);
                return;
            }
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey))
            {
                Log.ErrorWithMaxCount("消息处理追踪缺少稳定店铺身份，事件未入队。", 20);
                return;
            }

            var key = shop.ShopKey + "|" + seller + "|" + buyer;
            if (string.IsNullOrWhiteSpace(turnKey))
                turnKey = ResponseProgressTracker.ResolveCurrentTraceTurnKey(seller, buyer, shop.ShopKey);
            else
            {
                var expectedTurnPrefix = shop.ShopKey + "#" + seller + "#" + buyer + "#turn:";
                if (!turnKey.StartsWith(expectedTurnPrefix, StringComparison.Ordinal))
                {
                    Log.ErrorWithMaxCount("消息处理追踪拒绝与当前店铺/买家不匹配的turn身份。", 20);
                    return;
                }
            }
            var activeKey = string.IsNullOrWhiteSpace(turnKey)
                ? key
                : key + "|turn:" + turnKey;
            var hasTurnScope = !string.IsNullOrWhiteSpace(turnKey);
            var now = DateTime.Now;
            // A buyer can have several independent generations in flight. A terminal
            // event for one generation must close only that generation's trace, never
            // the conversation-wide pointer used by a newer question.
            var context = Active.AddOrUpdate(
                activeKey,
                _ => new ActiveTrace
                {
                    TraceId = Guid.NewGuid().ToString("N"),
                    LastAt = now,
                    Terminal = terminal
                },
                (_, existing) =>
                {
                    if (existing == null
                        || (!hasTurnScope && startOrRefresh && now - existing.LastAt > TimeSpan.FromSeconds(5)))
                        return new ActiveTrace
                        {
                            TraceId = Guid.NewGuid().ToString("N"),
                            LastAt = now,
                            Terminal = terminal
                        };
                    // Replace immutable snapshots so CleanupActive can remove only the
                    // exact stale value it inspected, not a concurrently refreshed trace.
                    return new ActiveTrace
                    {
                        TraceId = existing.TraceId,
                        LastAt = now,
                        Terminal = existing.Terminal || terminal
                    };
                });

            var state = States.GetOrAdd(shop.ShopKey, _ => new ShopTraceState { Shop = shop });
            state.Shop = shop;
            state.Pending.Enqueue(new TraceItem
            {
                EventId = Guid.NewGuid().ToString("N"),
                TraceId = context.TraceId,
                Seller = seller,
                Buyer = buyer,
                Stage = Safe(stage, 80),
                Status = Safe(status, 40),
                Summary = Safe(summary, 300),
                Detail = Safe(detail, 1800),
                DurationMs = Math.Max(0, Math.Min(3600000, durationMs)),
                OccurredAt = now
            });

            while (state.Pending.Count > 2500)
            {
                TraceItem ignored;
                if (!state.Pending.TryDequeue(out ignored)) break;
            }

            if (terminal && !hasTurnScope)
            {
                // Conversation-level observations retain their legacy close behavior.
                // Turn-scoped traces remain addressable for delayed send echoes and
                // late-answer diagnostics; CleanupActive reclaims them after 10 minutes.
                ActiveTrace ignored;
                Active.TryRemove(activeKey, out ignored);
            }
        }

        private static void FlushDue()
        {
            if (Interlocked.Exchange(ref _flushRunning, 1) != 0) return;
            try
            {
                CleanupActive();
                var durableShops = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in SendDeliveryWatchdog.ReadUnuploadedReplyShops())
                {
                    try
                    {
                        var shop = ShopContextLocator.ResolveRuntimeByShopKey(row.ShopKey);
                        if (shop == null || !string.Equals(shop.ShopKey, row.ShopKey, StringComparison.Ordinal)
                            ) continue;
                        var state = States.GetOrAdd(shop.ShopKey, _ => new ShopTraceState { Shop = shop });
                        state.Shop = shop;
                        durableShops.Add(shop.ShopKey);
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("已发送Bot回复追踪暂无法恢复店铺：" + ex.GetType().Name, 10);
                    }
                }
                foreach (var state in States.Values)
                {
                    if (state == null || (state.Pending.IsEmpty && !durableShops.Contains(state.Shop.ShopKey))) continue;
                    QueueSync(state);
                }
            }
            catch (Exception ex)
            {
                // Timer callbacks must not crash the process on a transient database error.
                Log.ErrorWithMaxCount("扫描已发送Bot回复追踪失败：" + ex.GetType().Name, 10);
                foreach (var state in States.Values)
                    if (state != null && !state.Pending.IsEmpty) QueueSync(state);
            }
            finally { Interlocked.Exchange(ref _flushRunning, 0); }
        }

        private static void CleanupActive()
        {
            var threshold = DateTime.Now.AddMinutes(-10);
            foreach (var pair in Active.ToArray())
            {
                if (pair.Value != null && pair.Value.LastAt >= threshold) continue;
                ((ICollection<KeyValuePair<string, ActiveTrace>>)Active).Remove(pair);
            }

            // Turn-scoped traces are retained briefly after terminal events so delayed
            // echoes can reconcile. Bound that retention without evicting live generations.
            var excess = Active.Count - MaxActiveTraces;
            if (excess <= 0) return;
            foreach (var pair in Active.ToArray()
                .Where(x => x.Value != null && x.Value.Terminal)
                .OrderBy(x => x.Value.LastAt))
            {
                if (excess <= 0) break;
                if (((ICollection<KeyValuePair<string, ActiveTrace>>)Active).Remove(pair))
                    excess--;
            }
            if (excess > 0)
                Log.ErrorWithMaxCount("消息处理追踪活动turn数量超过安全缓存上限；保留未终态turn，等待其生命周期完成: active="
                    + Active.Count + ", limit=" + MaxActiveTraces, 10);
        }

        private static void QueueSync(ShopTraceState state)
        {
            if (Interlocked.Exchange(ref state.Syncing, 1) != 0) return;
            Task.Run(async () =>
            {
                try { await SyncOnceAsync(state); }
                catch (TaskCanceledException)
                {
                    Log.ErrorWithMaxCount(
                        "上传消息处理链路追踪超时：事件已保留并将在下一轮重试，pending="
                        + state.Pending.Count,
                        10);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount(
                        "上传消息处理链路追踪失败：事件已保留并将在下一轮重试，pending="
                        + state.Pending.Count + "，error=" + Safe(ex.Message, 300),
                        10);
                }
                finally { Interlocked.Exchange(ref state.Syncing, 0); }
            });
        }

        private static async Task SyncOnceAsync(ShopTraceState state)
        {
            var batch = new List<TraceItem>();
            TraceItem item;
            while (batch.Count < 250 && state.Pending.TryDequeue(out item))
            {
                if (item != null) batch.Add(item);
            }
            var durableIds = new List<string>();
            var durableEvents = new List<TraceItem>();

            try
            {
                // Bind this upload to one immutable shop snapshot across awaits.
                var uploadShop = state.Shop;
                foreach (var row in SendDeliveryWatchdog.ReadUnuploadedReplies(uploadShop.ShopKey, uploadShop.SellerNick, 100))
                {
                    if (IsOperatorSource(row.Source))
                    {
                        // Explicit operator-authored sends are not Bot messages.
                        SendDeliveryWatchdog.AcknowledgeReplyTraces(uploadShop.ShopKey, new[] { row.Id });
                        continue;
                    }
                    var events = BuildSentReplyEvents(row);
                    if (events.Count > 250)
                    {
                        Log.ErrorWithMaxCount("已发送Bot回复内容超过单批日志容量，保留检查点：" + row.Id, 10);
                        continue;
                    }
                    if (durableEvents.Count + events.Count > 250) break;
                    durableEvents.AddRange(events);
                    durableIds.Add(row.Id);
                }
                if (batch.Count == 0 && durableEvents.Count == 0) return;
                var connection = new ShopControlPlaneConnectionStore(uploadShop, Paths);
                var serverUrl = connection.GetServerUrl();
                string token;
                string error;
                if (string.IsNullOrWhiteSpace(serverUrl)
                    || !connection.TryGetToken(out token, out error)
                    || string.IsNullOrWhiteSpace(token))
                {
                    Requeue(state, batch);
                    return;
                }

                var payload = new JObject
                {
                    ["events"] = new JArray(batch.Concat(durableEvents).Select(ToJson))
                };

                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
                using (var http = new HttpClient(handler))
                using (var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    serverUrl.TrimEnd('/') + "/api/runtime/v1/message-processing-traces/batch"))
                {
                    http.Timeout = TimeSpan.FromSeconds(15);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                    request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot-processing-trace/1.0");
                    request.Headers.TryAddWithoutValidation("X-Shop-Id", uploadShop.ShopKey);
                    request.Headers.TryAddWithoutValidation("X-Shop-Key", uploadShop.ShopKey);
                    request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                    using (var response = await http.SendAsync(request))
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("HTTP " + (int)response.StatusCode + " " + Safe(body, 500));
                        var acknowledgement = JObject.Parse(body);
                        if (acknowledgement.Value<bool?>("ok") != true
                            || !string.Equals(acknowledgement.Value<string>("shop_key"), uploadShop.ShopKey, StringComparison.Ordinal))
                            throw new InvalidOperationException("消息处理日志服务端确认与当前 ShopId 不匹配。");
                        // Server INSERT OR IGNORE uses stable event IDs. If acknowledgement
                        // persistence fails or the process dies, replay is idempotent.
                        SendDeliveryWatchdog.AcknowledgeReplyTraces(uploadShop.ShopKey, durableIds);
                    }
                }
            }
            catch
            {
                Requeue(state, batch);
                throw;
            }
        }

        private static List<TraceItem> BuildSentReplyEvents(SendDeliveryWatchdogPendingRow row)
        {
            var result = new List<TraceItem>();
            var answer = row.Answer ?? string.Empty;
            var parts = new List<string>();
            for (var offset = 0; offset < answer.Length;)
            {
                var length = Math.Min(1200, answer.Length - offset);
                if (offset + length < answer.Length && char.IsHighSurrogate(answer[offset + length - 1]))
                    length--;
                parts.Add(answer.Substring(offset, length));
                offset += length;
            }
            if (parts.Count == 0) parts.Add(string.Empty);
            // Preserve the time of the physical send even if the positive echo,
            // restart recovery or HTTP upload happens hours later.
            var occurredAt = row.WatchStartedAtTicks > 0
                ? new DateTime(row.WatchStartedAtTicks)
                : (row.UpdatedAtTicks > 0 ? new DateTime(row.UpdatedAtTicks) : DateTime.Now);
            var source = string.IsNullOrWhiteSpace(row.Source) ? "自动发送（来源未标注）" : row.Source;
            for (var i = 0; i < parts.Count; i++)
            {
                var detail = "来源=" + Safe(source, 160)
                    + "；触发=" + Safe(row.Question, 240)
                    + "；发送证据=" + Safe(row.SubmissionEvidence, 200)
                    + "；消息内容（" + (i + 1) + "/" + parts.Count + "）：\n" + parts[i];
                result.Add(new TraceItem
                {
                    EventId = "bot-send-" + row.Id + "-" + i,
                    TraceId = "bot-send-" + row.Id,
                    Seller = Safe(row.Seller, 160),
                    Buyer = Safe(row.Buyer, 160),
                    Stage = i == 0 ? "bot_reply_sent" : "bot_reply_content_part",
                    Status = i == 0 ? "success" : "detail",
                    Summary = (i == 0 ? "Bot实际发送回复 · " : "Bot回复内容续段 · ") + Safe(source, 160),
                    Detail = detail,
                    OccurredAt = occurredAt
                });
            }
            return result;
        }

        private static void Requeue(ShopTraceState state, IList<TraceItem> batch)
        {
            foreach (var item in batch ?? new List<TraceItem>())
                if (item != null) state.Pending.Enqueue(item);
        }

        private static JObject ToJson(TraceItem item)
        {
            return new JObject
            {
                ["event_id"] = item.EventId,
                ["trace_id"] = item.TraceId,
                ["seller"] = item.Seller,
                ["buyer"] = item.Buyer,
                ["stage"] = item.Stage,
                ["status"] = item.Status,
                ["summary"] = item.Summary,
                ["detail"] = item.Detail,
                ["duration_ms"] = item.DurationMs,
                ["occurred_at"] = item.OccurredAt.ToUniversalTime().ToString("o")
            };
        }

        private static string Safe(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            if (value.Length <= max) return value;
            var length = Math.Max(0, max - 3);
            if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
            return max < 3 ? value.Substring(0, max) : value.Substring(0, length) + "...";
        }
    }
}
