using Bot.Knowledge;
using BotLib;
using Bot.ShopScope;
using Newtonsoft.Json.Linq;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    public class MyOpenAI
    {
        public static ChatClient ChatClient { get; set; }

        private static string systemPrompt;
        private static string lastConfigFingerprint;
        private static readonly HttpClient SharedHttp = CreateSharedHttpClient();

        private static HttpClient CreateSharedHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = WebRequest.DefaultWebProxy
            };
            var http = new HttpClient(handler);
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "qianniu-bot/" + Bot.UpdateNs.BotUpdateService.CurrentVersion);
            return http;
        }

        private static string DefaultSystemPrompt
        {
            get
            {
                return "你是淘宝店铺客服助手。只回复买家当前问题，语气像真人客服，简短自然。基于Knowledge V2、店铺规则和可核实的平台事实自动答复；不要编造库存、价格、物流、订单状态、退款或赔偿结果。缺少事实时，明确说明暂时无法核实，并询问买家补充最少必要信息或引导查看平台页面，不要要求人工审批。";
            }
        }

        private static string ReplyStyleGuard
        {
            get
            {
                return "\n\n固定回复规则：每次最多1句话，优先20到35个字，最多不超过60个字；不要连续说多个解决方案；不要反复感谢、不要过度客套、不要像机器人话术；不要重复称呼“亲”；买家只发数字、手机号、账号、型号、表情、嗯/好/好的/是的/谢谢时，必须先结合最近一轮客服提问理解其含义，不要脱离上下文扩展营销。";
            }
        }

        private static string TimelineGuard
        {
            get
            {
                return "\n\n会话时间线规则：后续 messages 中包含同一客服与同一买家的最近聊天记录，并带有本地时间。必须严格按时间顺序理解；买家仅回复一串数字、手机号、账号、验证码、型号或短字符时，优先关联时间上最近且尚待回答的客服问题。较长时间间隔后不要强行延续旧话题；不得引用其他买家的内容；被客服撤回的回复不属于有效上下文，也不得再次发送。";
            }
        }

        private static string HumanConversationGuard
        {
            get
            {
                return "\n\n真人客服式会话规则：买家可能把一句话拆成多条发送，换行表示同一轮消息的先后顺序。先判断这些消息是同一句拆分、补充信息、纠正前文、连续追问、重复催促、寒暄后提问、只回复数字/型号，还是多个相关问题；不要按每一行逐条作答，只发送一条合并后的自然回复。后一条明确纠正前文时，以后一条为准；同义重复和连续问号只回应一次；寒暄与实际问题同时出现时直接处理实际问题；买家说“好的、嗯、知道了、谢谢、解决了”时简短收尾，不重新讲方案；信息不足时只追问一个最关键的信息；多个相关问题可在一句到两句内合并处理，多个无关问题优先处理最新或最影响交易的一项，再自然询问另一项。生成答案后如果买家又发来新消息，旧答案应作废，结合新消息重新生成。看到[图片]、[视频]、[语音]、[表情]等占位符时，不得假装看懂未解析的内容。";
            }
        }

        private static string BuildSystemPrompt(string prompt)
        {
            var basePrompt = string.IsNullOrWhiteSpace(prompt) ? DefaultSystemPrompt : prompt.Trim();
            if (basePrompt.Contains("固定回复规则")) return basePrompt + TimelineGuard + HumanConversationGuard + AutonomousReplyGuard;
            return basePrompt + ReplyStyleGuard + TimelineGuard + HumanConversationGuard + AutonomousReplyGuard;
        }

        private static string AutonomousReplyGuard
        {
            get
            {
                return "\n\n无人值守自动答复规则：正常咨询、退款/售后咨询、投诉、差评、发票、账号安全和订单问题均由系统自动理解并答复，不得要求人工逐条审批或等待人工授权。只能依据Knowledge V2、店铺已配置规则及可核实的平台/订单事实回答；无法核实的价格、库存、订单状态、物流时效、退款或赔偿结果，必须明确说明目前无法确认，并询问最少必要信息或说明平台自助查询步骤。不得编造已退款、已到账、已发货、已完成等状态，不得承诺未经授权的交易操作；不得索取或复述密码、验证码、完整身份证号或银行卡号。上游不可用时使用安全兜底，不把问题转交人工审批。";
            }
        }

        private static bool EnsureConfig()
        {
            try
            {
                var endpoints = AiEndpointStore.GetEnabledEndpoints();
                if (endpoints.Count < 1) return false;

                var primary = endpoints.First();
                systemPrompt = BuildSystemPrompt(string.IsNullOrWhiteSpace(primary.SystemPrompt) ? Params.Robot.GetSystemPrompt() : primary.SystemPrompt);
                var featureFingerprint = BotFeatureStore.GetMessagePolicy().Tone + ":" + BotFeatureStore.GetAutoReplyRules().Enabled;
                var fingerprint = string.Join("|", endpoints.Select(e => string.Format("{0}:{1}:{2}:{3}", e.Name, e.BaseUrl, e.TextModel, e.Enabled))) + "|" + featureFingerprint;
                if (fingerprint != lastConfigFingerprint)
                {
                    lastConfigFingerprint = fingerprint;
                    Log.Info("AI配置加载成功, endpointCount=" + endpoints.Count + ", primary=" + primary.Name + ", model=" + primary.TextModel + ", baseUrl=" + primary.BaseUrl);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                return false;
            }
        }

        private static string NormalizeBaseUrl(string baseUrl)
        {
            baseUrl = (baseUrl ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(baseUrl)) baseUrl = "https://api.openai.com/v1";
            baseUrl = baseUrl.TrimEnd('/');
            if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return baseUrl;
            return baseUrl + "/chat/completions";
        }

        private static string SafeError(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return "未知错误";
            msg = msg.Replace("\r", " ").Replace("\n", " ").Trim();

            // Provider error bodies are untrusted. Never allow a proxy/provider to echo
            // request credentials into client logs, UI status, or the final error response.
            msg = System.Text.RegularExpressions.Regex.Replace(
                msg,
                @"(?i)\bBearer\s+[A-Za-z0-9._~+/\-]+=*",
                "Bearer [REDACTED]");
            msg = System.Text.RegularExpressions.Regex.Replace(
                msg,
                @"(?i)([""']?(?:api[_-]?key|access[_-]?token|refresh[_-]?token|authorization|password|secret|token)[""']?\s*[:=]\s*)[""']?[^""'&,\s}]+[""']?",
                "$1[REDACTED]");
            msg = System.Text.RegularExpressions.Regex.Replace(
                msg,
                @"\b(?:sk-[A-Za-z0-9_-]{12,}|qns_[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9_]{12,})\b",
                "[REDACTED]");

            if (msg.Length > 500) msg = msg.Substring(0, 500) + "...";
            return msg;
        }

        private sealed class RuntimeEndpointAuthority
        {
            public bool IsControlPlane;
            public ShopContext Shop;
            public string Url;
            public string Token;
        }

        private static bool IsControlPlaneEndpoint(AiEndpointConfig endpoint)
        {
            if (endpoint == null) return false;
            if (string.Equals(endpoint.Type, "服务端控制面", StringComparison.OrdinalIgnoreCase)
                || string.Equals(endpoint.Id, "control-plane-gateway", StringComparison.OrdinalIgnoreCase))
                return true;

            // ShopScopedParamBridge materializes a per-shop proxy endpoint in memory.
            // Its explicit Type is "ControlPlane" and its URL already contains the
            // authenticated /ai-proxy/{ShopId} route. Treat it as control-plane traffic
            // so the canonical ShopId headers are attached instead of sending it as a
            // generic provider request.
            return string.Equals(endpoint.Type, "ControlPlane", StringComparison.OrdinalIgnoreCase)
                && endpoint.BaseUrl != null
                && endpoint.BaseUrl.IndexOf("/api/runtime/v1/ai-proxy/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryResolveRuntimeEndpointAuthority(
            AiEndpointConfig endpoint,
            out RuntimeEndpointAuthority authority,
            out string error)
        {
            authority = null;
            error = string.Empty;
            if (endpoint == null)
            {
                error = "AI接口配置为空";
                return false;
            }

            if (!IsControlPlaneEndpoint(endpoint))
            {
                authority = new RuntimeEndpointAuthority
                {
                    IsControlPlane = false,
                    Url = NormalizeBaseUrl(endpoint.BaseUrl),
                    Token = (endpoint.ApiKey ?? string.Empty).Trim()
                };
                return !string.IsNullOrWhiteSpace(authority.Token);
            }

            ShopContext shop;
            string serverUrl;
            string token;
            if (!ShopRuntimeCredentialAuthority.ResolveForCurrentShop(
                out shop,
                out serverUrl,
                out token,
                out error))
            {
                return false;
            }
            authority = new RuntimeEndpointAuthority
            {
                IsControlPlane = true,
                Shop = shop,
                // The generated shop proxy endpoint must retain its explicit route;
                // legacy gateway endpoints continue using the server's OpenAI-compatible /v1 route.
                Url = endpoint.BaseUrl != null
                    && endpoint.BaseUrl.IndexOf("/api/runtime/v1/ai-proxy/", StringComparison.OrdinalIgnoreCase) >= 0
                    ? NormalizeBaseUrl(endpoint.BaseUrl)
                    : NormalizeBaseUrl(serverUrl.TrimEnd('/') + "/v1"),
                Token = token
            };
            return true;
        }

        private static bool TryRecoverControlPlaneUnauthorized(
            RuntimeEndpointAuthority rejected,
            out RuntimeEndpointAuthority recovered,
            out string error)
        {
            recovered = null;
            error = string.Empty;
            if (rejected == null || !rejected.IsControlPlane || rejected.Shop == null)
            {
                error = "当前接口不是可恢复的同店控制面调用";
                return false;
            }
            try
            {
                var result = ShopRuntimeCredentialAuthority
                    .RecoverUnauthorizedAsync(rejected.Shop, rejected.Token)
                    .GetAwaiter().GetResult();
                if (result == null || !result.Success || string.IsNullOrWhiteSpace(result.Token))
                {
                    error = result == null ? "同店401恢复没有返回结果" : result.Error;
                    return false;
                }
                recovered = new RuntimeEndpointAuthority
                {
                    IsControlPlane = true,
                    Shop = rejected.Shop,
                    // Keep the same endpoint path during same-shop credential recovery.
                    Url = rejected.Url,
                    Token = result.Token
                };
                return true;
            }
            catch (Exception ex)
            {
                error = SafeError(ex.Message);
                return false;
            }
        }

        private static async Task<string> ReadResponseBodyWithCancellationAsync(
            HttpContent content,
            CancellationToken cancellationToken)
        {
            if (content == null) return string.Empty;
            cancellationToken.ThrowIfCancellationRequested();
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = await stream.ReadAsync(
                        chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false);
                    if (read <= 0) break;
                    buffer.Write(chunk, 0, read);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return Encoding.UTF8.GetString(buffer.ToArray());
            }
        }

        private static JObject CreateMessage(string role, string content)
        {
            return new JObject
            {
                ["role"] = role,
                ["content"] = content ?? string.Empty
            };
        }

        private static string ExtractAnswer(string responseBody)
        {
            var json = JObject.Parse(responseBody);
            var content = json["choices"]?[0]?["message"]?["content"];
            if (content == null) return string.Empty;
            if (content.Type == JTokenType.String) return content.ToString();
            return content.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static int GetIntToken(JToken token)
        {
            if (token == null) return 0;
            int value;
            return int.TryParse(token.ToString(), out value) ? value : 0;
        }

        private static int EstimateTokens(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return Math.Max(1, text.Length / 2);
        }

        private static void FillUsage(ApiCallResult result, string payloadText, string answerText, string responseBody)
        {
            try
            {
                var json = JObject.Parse(responseBody);
                result.InputTokens = GetIntToken(json["usage"]?["prompt_tokens"]);
                result.OutputTokens = GetIntToken(json["usage"]?["completion_tokens"]);
                result.TotalTokens = GetIntToken(json["usage"]?["total_tokens"]);
            }
            catch
            {
            }

            if (result.InputTokens <= 0) result.InputTokens = EstimateTokens(payloadText);
            if (result.OutputTokens <= 0) result.OutputTokens = EstimateTokens(answerText);
            if (result.TotalTokens <= 0) result.TotalTokens = result.InputTokens + result.OutputTokens;
        }

        private static string CleanAnswer(string answer)
        {
            answer = (answer ?? string.Empty).Trim();
            answer = answer.Replace("\r", " ").Replace("\n", " ");
            while (answer.Contains("  ")) answer = answer.Replace("  ", " ");
            if (answer.Length > 80)
            {
                answer = answer.Substring(0, 80).TrimEnd('，', '。', '；', '、', ' ') + "。";
            }
            return answer;
        }

        private static ApiCallResult CallChatCompletions(AiEndpointConfig endpoint, JArray messages)
        {
            var sw = Stopwatch.StartNew();
            RuntimeEndpointAuthority authority;
            string authorityError;
            if (!TryResolveRuntimeEndpointAuthority(endpoint, out authority, out authorityError))
            {
                sw.Stop();
                return new ApiCallResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Error = "运行时凭据解析失败：" + SafeError(authorityError)
                };
            }

            var payload = new JObject
            {
                ["model"] = endpoint.TextModel,
                ["messages"] = messages,
                ["temperature"] = 0.15,
                ["max_tokens"] = 120
            };
            var payloadText = payload.ToString(Newtonsoft.Json.Formatting.None);

            try
            {
                var timeoutSeconds = endpoint.TimeoutSeconds <= 0 ? 35 : endpoint.TimeoutSeconds;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Post, authority.Url))
                    using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authority.Token);
                        if (authority.IsControlPlane && authority.Shop != null)
                        {
                            request.Headers.TryAddWithoutValidation("X-Shop-Id", authority.Shop.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Key", authority.Shop.ShopId);
                        }
                        request.Content = new StringContent(payloadText, Encoding.UTF8, "application/json");
                        using (var response = SharedHttp.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            cancellation.Token).GetAwaiter().GetResult())
                        {
                            var body = ReadResponseBodyWithCancellationAsync(
                                response.Content, cancellation.Token).GetAwaiter().GetResult();
                            if (response.StatusCode == HttpStatusCode.Unauthorized
                                && authority.IsControlPlane
                                && attempt == 0)
                            {
                                RuntimeEndpointAuthority recovered;
                                string recoveryError;
                                if (TryRecoverControlPlaneUnauthorized(authority, out recovered, out recoveryError))
                                {
                                    authority = recovered;
                                    continue;
                                }
                                sw.Stop();
                                return new ApiCallResult
                                {
                                    Success = false,
                                    LatencyMs = sw.ElapsedMilliseconds,
                                    Error = "HTTP 401 Unauthorized，同店凭据恢复失败并已停止重试：" + SafeError(recoveryError),
                                    InputTokens = EstimateTokens(payloadText),
                                    TotalTokens = EstimateTokens(payloadText)
                                };
                            }

                            sw.Stop();
                            if (!response.IsSuccessStatusCode)
                            {
                                var failed = new ApiCallResult
                                {
                                    Success = false,
                                    LatencyMs = sw.ElapsedMilliseconds,
                                    Error = "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + "，接口返回：" + SafeError(body)
                                };
                                failed.InputTokens = EstimateTokens(payloadText);
                                failed.TotalTokens = failed.InputTokens;
                                return failed;
                            }

                            var answer = CleanAnswer(ExtractAnswer(body));
                            if (string.IsNullOrWhiteSpace(answer))
                            {
                                var empty = new ApiCallResult
                                {
                                    Success = false,
                                    LatencyMs = sw.ElapsedMilliseconds,
                                    Error = "HTTP 200，但未解析到 choices[0].message.content。原始返回：" + SafeError(body)
                                };
                                empty.InputTokens = EstimateTokens(payloadText);
                                empty.TotalTokens = empty.InputTokens;
                                return empty;
                            }

                            var ok = new ApiCallResult
                            {
                                Success = true,
                                Answer = answer,
                                Raw = body,
                                LatencyMs = sw.ElapsedMilliseconds
                            };
                            FillUsage(ok, payloadText, answer, body);
                            return ok;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new ApiCallResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Error = SafeError(ex.Message),
                    InputTokens = EstimateTokens(payloadText),
                    TotalTokens = EstimateTokens(payloadText)
                };
            }

            sw.Stop();
            return new ApiCallResult
            {
                Success = false,
                LatencyMs = sw.ElapsedMilliseconds,
                Error = "控制面401恢复重试未得到终态结果",
                InputTokens = EstimateTokens(payloadText),
                TotalTokens = EstimateTokens(payloadText)
            };
        }

        public static StructuredChatResult CallStructuredChat(JArray messages, int maxTokens, double temperature)
        {
            return CallStructuredChat(messages, maxTokens, temperature, 0, CancellationToken.None);
        }

        public static StructuredChatResult CallStructuredChat(JArray messages, int maxTokens, double temperature, int timeoutSeconds, CancellationToken cancellationToken)
        {
            return CallStructuredChat(messages, maxTokens, temperature, timeoutSeconds, cancellationToken, false);
        }

        public static StructuredChatResult CallStructuredChat(
            JArray messages,
            int maxTokens,
            double temperature,
            int timeoutSeconds,
            CancellationToken cancellationToken,
            bool chatProtocolOnly)
        {
            var endpoints = AiEndpointStore.GetEnabledEndpoints();
            if (endpoints.Count < 1)
            {
                return new StructuredChatResult { Success = false, Error = "请先在【设置 → API接口】中配置并启用至少一个可用的 AI 接口。" };
            }
            var errors = new List<string>();
            foreach (var endpoint in endpoints)
            {
                StructuredChatResult result;
                var endpointTimer = Stopwatch.StartNew();
                try
                {
                    result = CallRawChatCompletions(
                        endpoint, messages, maxTokens, temperature, timeoutSeconds,
                        cancellationToken, chatProtocolOnly);
                }
                catch (OperationCanceledException ex)
                {
                    endpointTimer.Stop();
                    // CallRawChatCompletions uses a linked CancelAfter deadline and
                    // propagates OperationCanceledException. A caller cancellation must
                    // remain terminal, but an endpoint's own timeout must not abort the
                    // endpoint failover loop before trying the remaining configured APIs.
                    if (cancellationToken.IsCancellationRequested) throw;
                    result = new StructuredChatResult
                    {
                        Success = false,
                        LatencyMs = endpointTimer.ElapsedMilliseconds,
                        Error = "AI接口请求超时（HTTP deadline取消）：" + SafeError(ex.Message)
                    };
                }
                BotRuntimeStats.RecordAiCall(endpoint, result.InputTokens, result.OutputTokens, result.Success, result.LatencyMs, result.Success ? "成功" : result.Error);
                endpoint.LastLatencyMs = result.LatencyMs;
                endpoint.LastStatus = result.Success ? "可用" : "失败：" + result.Error;
                if (result.Success) return result;
                var err = endpoint.Name + "：" + result.Error;
                errors.Add(err);
                Log.Error("AI结构化接口调用失败：" + err);
            }
            return new StructuredChatResult { Success = false, Error = string.Join("；", errors) };
        }

        private static StructuredChatResult CallRawChatCompletions(AiEndpointConfig endpoint, JArray messages, int maxTokens, double temperature)
        {
            return CallRawChatCompletions(endpoint, messages, maxTokens, temperature, 0, CancellationToken.None);
        }

        private static StructuredChatResult CallRawChatCompletions(AiEndpointConfig endpoint, JArray messages, int maxTokens, double temperature, int timeoutSeconds, CancellationToken cancellationToken)
        {
            return CallRawChatCompletions(endpoint, messages, maxTokens, temperature, timeoutSeconds, cancellationToken, false);
        }

        private static StructuredChatResult CallRawChatCompletions(
            AiEndpointConfig endpoint,
            JArray messages,
            int maxTokens,
            double temperature,
            int timeoutSeconds,
            CancellationToken cancellationToken,
            bool chatProtocolOnly)
        {
            var sw = Stopwatch.StartNew();
            RuntimeEndpointAuthority authority;
            string authorityError;
            if (!TryResolveRuntimeEndpointAuthority(endpoint, out authority, out authorityError))
            {
                sw.Stop();
                return new StructuredChatResult
                {
                    Success = false,
                    LatencyMs = sw.ElapsedMilliseconds,
                    Error = "运行时凭据解析失败：" + SafeError(authorityError)
                };
            }

            var payload = new JObject
            {
                ["model"] = endpoint.TextModel,
                ["messages"] = messages,
                ["temperature"] = temperature,
                ["max_tokens"] = maxTokens <= 0 ? 2000 : maxTokens
            };
            var payloadText = payload.ToString(Newtonsoft.Json.Formatting.None);
            try
            {
                var effectiveTimeout = timeoutSeconds > 0
                    ? timeoutSeconds
                    : (endpoint.TimeoutSeconds <= 0 ? 60 : Math.Max(endpoint.TimeoutSeconds, 60));
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using (var http = new HttpClient())
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    using (var request = new HttpRequestMessage(HttpMethod.Post, authority.Url))
                    {
                        http.Timeout = Timeout.InfiniteTimeSpan;
                        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
                        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "qianniu-bot/" + Bot.UpdateNs.BotUpdateService.CurrentVersion);
                        deadline.CancelAfter(TimeSpan.FromSeconds(effectiveTimeout));
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authority.Token);
                        if (authority.IsControlPlane && authority.Shop != null)
                        {
                            request.Headers.TryAddWithoutValidation("X-Shop-Id", authority.Shop.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Key", authority.Shop.ShopId);
                        }
                        if (chatProtocolOnly)
                            request.Headers.TryAddWithoutValidation("X-QN-Allowed-Protocols", "chat");
                        request.Content = new StringContent(payloadText, Encoding.UTF8, "application/json");
                        using (var response = http.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            deadline.Token).GetAwaiter().GetResult())
                        {
                            var body = ReadResponseBodyWithCancellationAsync(
                                response.Content, deadline.Token).GetAwaiter().GetResult();
                            if (response.StatusCode == HttpStatusCode.Unauthorized
                                && authority.IsControlPlane
                                && attempt == 0)
                            {
                                RuntimeEndpointAuthority recovered;
                                string recoveryError;
                                if (TryRecoverControlPlaneUnauthorized(authority, out recovered, out recoveryError))
                                {
                                    authority = recovered;
                                    continue;
                                }
                                sw.Stop();
                                return new StructuredChatResult
                                {
                                    Success = false,
                                    LatencyMs = sw.ElapsedMilliseconds,
                                    Error = "HTTP 401 Unauthorized，同店凭据恢复失败并已停止重试：" + SafeError(recoveryError),
                                    InputTokens = EstimateTokens(payloadText),
                                    TotalTokens = EstimateTokens(payloadText),
                                    Raw = body
                                };
                            }

                            sw.Stop();
                            if (!response.IsSuccessStatusCode)
                            {
                                return new StructuredChatResult { Success = false, LatencyMs = sw.ElapsedMilliseconds, Error = "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + "，接口返回：" + SafeError(body), InputTokens = EstimateTokens(payloadText), TotalTokens = EstimateTokens(payloadText), Raw = body };
                            }
                            var answer = ExtractAnswer(body);
                            if (string.IsNullOrWhiteSpace(answer))
                            {
                                return new StructuredChatResult { Success = false, LatencyMs = sw.ElapsedMilliseconds, Error = "HTTP 200，但未解析到 choices[0].message.content。原始返回：" + SafeError(body), InputTokens = EstimateTokens(payloadText), TotalTokens = EstimateTokens(payloadText), Raw = body };
                            }
                            var ok = new StructuredChatResult
                            {
                                Success = true,
                                Answer = answer.Trim(),
                                Raw = body,
                                LatencyMs = sw.ElapsedMilliseconds,
                                EndpointName = endpoint.Name ?? string.Empty,
                                Model = endpoint.TextModel ?? string.Empty,
                                Protocol = "openai_chat_completions"
                            };
                            FillUsage(ok, payloadText, answer, body);
                            return ok;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new StructuredChatResult { Success = false, LatencyMs = sw.ElapsedMilliseconds, Error = SafeError(ex.Message), InputTokens = EstimateTokens(payloadText), TotalTokens = EstimateTokens(payloadText) };
            }

            sw.Stop();
            return new StructuredChatResult { Success = false, LatencyMs = sw.ElapsedMilliseconds, Error = "控制面401恢复重试未得到终态结果", InputTokens = EstimateTokens(payloadText), TotalTokens = EstimateTokens(payloadText) };
        }

        public static string TestConnection(string baseUrl, string apiKey, string model, string prompt)
        {
            var endpoint = new AiEndpointConfig
            {
                Name = "测试接口",
                Type = "OpenAI兼容",
                BaseUrl = (baseUrl ?? string.Empty).Trim(),
                ApiKey = (apiKey ?? string.Empty).Trim(),
                Model = (model ?? string.Empty).Trim(),
                TextModel = (model ?? string.Empty).Trim(),
                SystemPrompt = prompt ?? string.Empty,
                Enabled = true,
                Priority = 1,
                TimeoutSeconds = 35
            };
            return TestConnection(endpoint);
        }

        public static string TestConnection(AiEndpointConfig endpoint)
        {
            try
            {
                if (endpoint == null) return "失败：接口配置为空。";
                endpoint.BaseUrl = (endpoint.BaseUrl ?? string.Empty).Trim();
                endpoint.ApiKey = (endpoint.ApiKey ?? string.Empty).Trim();
                endpoint.NormalizeVisionDefaults();
                endpoint.TextModel = (endpoint.TextModel ?? string.Empty).Trim();

                if (string.IsNullOrEmpty(endpoint.ApiKey)) return "失败：ApiKey 为空。";
                if (string.IsNullOrEmpty(endpoint.TextModel)) return "失败：Model 为空。";
                if (!string.IsNullOrEmpty(endpoint.BaseUrl)
                    && !endpoint.BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !endpoint.BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return "失败：BaseUrl 必须以 http:// 或 https:// 开头。";
                }

                var prompt = BuildSystemPrompt(endpoint.SystemPrompt);
                var messages = new JArray
                {
                    CreateMessage("system", prompt),
                    CreateMessage("user", "请只回复：连接测试成功")
                };
                var result = CallChatCompletions(endpoint, messages);
                endpoint.LastLatencyMs = result.LatencyMs;
                endpoint.LastTestTime = DateTime.Now;
                endpoint.LastStatus = result.Success ? "可用" : "失败：" + result.Error;
                if (!result.Success) return "失败：" + result.Error;
                return "成功：API 连接正常。模型回复：" + SafeError(result.Answer) + "，耗时 " + result.LatencyMs + "ms";
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                return "失败：" + SafeError(ex.Message);
            }
        }

        public static string GetAnswer(string seller, string buyer, string question)
        {
            return GetAnswer(seller, buyer, question, false);
        }

        internal static string GetAnswer(
            string seller,
            string buyer,
            string question,
            bool deferLearningUntilDelivered)
        {
            AutoReplyRuleDecision matchedRuleDecision = null;
            try
            {
                string presetReply;
                if (ConversationContextStore.TryTakeProductLinkReply(seller, buyer, question, out presetReply))
                {
                    if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, presetReply))
                    {
                        return "错误：该预设回复已被客服撤回，未再次发送。";
                    }
                    Log.Info("商品链接使用本地预设回复，未调用AI接口。buyer=" + buyer);
                    KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, presetReply, "本地");
                    return presetReply;
                }

                if (string.IsNullOrWhiteSpace(question)) return "错误：买家消息为空，未调用AI。";

                string silenceReason;
                if (ReceptionFlowPolicy.TryChooseSilence(seller, buyer, question, out silenceReason))
                    return ReceptionFlowPolicy.SilentMarker + silenceReason;

                var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question);
                matchedRuleDecision = manualDecision;
                if (manualDecision.Matched)
                {
                    HandoffNotificationService.QueueNotify(seller, buyer, question, manualDecision);
                    if (!manualDecision.UseAiReply)
                    {
                        var fixedReply = BotFeatureStore.ApplyOutputPolicy(manualDecision.ReplyText);
                        KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, fixedReply, "自动规则固定答复");
                        return fixedReply;
                    }
                    Log.Info("买家消息命中风险关键词自动处理规则，继续Knowledge V2与AI自动答复，不等待人工审批。buyer=" + buyer);
                }

                var v2Decision = KnowledgeEngineV2Service.Resolve(seller, buyer, question);
                if (v2Decision != null && v2Decision.CanDirectReply
                    && !string.IsNullOrWhiteSpace(v2Decision.Answer))
                {
                    var direct = BotFeatureStore.ApplyOutputPolicy(v2Decision.Answer);
                    if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, direct))
                        return "错误：该 Knowledge V2 答案已被客服撤回，未再次发送。";
                    KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, direct, "Knowledge V2直答");
                    return direct;
                }
                var knowledgeV2ContextAddon = KnowledgeEngineV2RuntimeBridge.BuildContextPromptAddon(v2Decision);

                if (!EnsureConfig())
                {
                    var ruleFallback = GetAutoRuleFallback(matchedRuleDecision);
                    return string.IsNullOrWhiteSpace(ruleFallback)
                        ? "错误：AI配置不完整，请检查 API接口 列表中的 BaseUrl / ApiKey / Model。"
                        : ruleFallback;
                }
                var endpoints = AiEndpointStore.GetEnabledEndpoints();
                if (endpoints.Count < 1)
                {
                    var ruleFallback = GetAutoRuleFallback(matchedRuleDecision);
                    return string.IsNullOrWhiteSpace(ruleFallback)
                        ? "错误：没有可用的AI接口，请在设置-API接口中启用至少一个接口。"
                        : ruleFallback;
                }

                var turns = ConversationContextStore.GetRecentTurns(seller, buyer, question, 18);
                var contextForKnowledge = new StringBuilder(question);
                foreach (var turn in turns)
                {
                    if (contextForKnowledge.Length > 3500) break;
                    contextForKnowledge.Append(' ').Append(turn.Text);
                }
                var dynamicSystemPrompt = systemPrompt + BotFeatureStore.BuildPromptAddon(
                    contextForKnowledge.ToString());
                dynamicSystemPrompt += knowledgeV2ContextAddon;
                dynamicSystemPrompt += RecentVisualContextService.BuildPromptAddon(seller, buyer, question);
                var messages = new JArray { CreateMessage("system", dynamicSystemPrompt) };

                foreach (var turn in turns)
                {
                    var time = turn.Timestamp == DateTime.MinValue ? "时间未知" : turn.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
                    var speaker = turn.Role == "assistant" ? "客服" : "买家";
                    messages.Add(CreateMessage(turn.Role, "[" + time + " " + speaker + "] " + turn.Text));
                }
                messages.Add(CreateMessage("user", "[当前消息 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 买家] " + question));

                var errors = new List<string>();
                foreach (var endpoint in endpoints)
                {
                    var result = CallChatCompletions(endpoint, messages);
                    BotRuntimeStats.RecordAiCall(endpoint, result.InputTokens, result.OutputTokens, result.Success, result.LatencyMs, result.Success ? "成功" : result.Error);
                    endpoint.LastLatencyMs = result.LatencyMs;
                    endpoint.LastStatus = result.Success ? "可用" : "失败：" + result.Error;
                    if (result.Success)
                    {
                        var finalAnswer = BotFeatureStore.ApplyOutputPolicy(result.Answer);
                        if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, finalAnswer))
                        {
                            return "错误：该回复已被客服撤回，已阻止再次发送。";
                        }
                        var answerSource = string.IsNullOrWhiteSpace(knowledgeV2ContextAddon)
                            ? "AI生成"
                            : "AI生成（Knowledge V2上下文）";
                        KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, finalAnswer, answerSource);
                        return finalAnswer;
                    }

                    var err = endpoint.Name + "：" + result.Error;
                    errors.Add(err);
                    Log.Error("AI接口调用失败：" + err);
                }

                var fallback = GetAutoRuleFallback(matchedRuleDecision);
                return string.IsNullOrWhiteSpace(fallback)
                    ? "错误：AI接口调用失败，未自动回复。" + string.Join("；", errors)
                    : fallback;
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                var fallback = GetAutoRuleFallback(matchedRuleDecision);
                return string.IsNullOrWhiteSpace(fallback)
                    ? "错误：AI接口调用失败，未自动回复。" + SafeError(ex.Message)
                    : fallback;
            }
        }

        private static string GetAutoRuleFallback(AutoReplyRuleDecision decision)
        {
            if (decision == null || !decision.Matched || !decision.UseAiReply
                || string.IsNullOrWhiteSpace(decision.ReplyText)) return string.Empty;
            var fallback = BotFeatureStore.ApplyOutputPolicy(decision.ReplyText);
            return string.IsNullOrWhiteSpace(fallback) || fallback.StartsWith("错误：", StringComparison.Ordinal)
                ? string.Empty
                : fallback;
        }

        public class ApiCallResult
        {
            public bool Success { get; set; }
            public string Answer { get; set; }
            public string Error { get; set; }
            public string Raw { get; set; }
            public int InputTokens { get; set; }
            public int OutputTokens { get; set; }
            public int TotalTokens { get; set; }
            public long LatencyMs { get; set; }
        }
    }

    public class StructuredChatResult : MyOpenAI.ApiCallResult
    {
        public string EndpointName { get; set; }
        public string Model { get; set; }
        public string Protocol { get; set; }
    }
}
