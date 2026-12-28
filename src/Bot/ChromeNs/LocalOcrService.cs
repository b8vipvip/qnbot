using Bot.ShopScope;
using BotLib;
using System.Collections.Concurrent;
using Newtonsoft.Json;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    public sealed class LocalOcrResult
    {
        public bool Success { get; set; }
        public string Text { get; set; }
        public double Confidence { get; set; }
        public long ElapsedMs { get; set; }
        public bool CacheHit { get; set; }
        public string Engine { get; set; }
        public string Error { get; set; }
        public string ImageSha256 { get; set; }
    }

    internal sealed class RemoteOcrResponse
    {
        public bool ok { get; set; }
        public string text { get; set; }
        public double confidence { get; set; }
        public long elapsedMs { get; set; }
        public string engine { get; set; }
        public string imageSha256 { get; set; }
    }

    internal sealed class LocalOcrCacheEnvelope
    {
        public string ImageSha256 { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string Text { get; set; }
        public double Confidence { get; set; }
        public string Engine { get; set; }
    }

    internal sealed class ServerOcrEndpoint
    {
        public string BaseUrl { get; set; }
        public string ApiKey { get; set; }
        public string ShopId { get; set; }
        public string Source { get; set; }
    }

    /// <summary>
    /// OCR facade retained for compatibility with the existing image-decision pipeline.
    /// Inference runs on the authenticated server control plane. Windows only hashes,
    /// caches and uploads the already-resolved image. Failures remain soft and fall
    /// through to the normal vision-provider pipeline.
    /// </summary>
    public static class LocalOcrService
    {
        private const int DefaultTimeoutMs = 22000; // Server 16s inference + admission/network margin.
        private const int MaxEvidenceChars = 6000;
        private const long MaxImageBytes = 8L * 1024L * 1024L;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);
        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly ConcurrentDictionary<string, Lazy<Task<LocalOcrResult>>> InFlight =
            new ConcurrentDictionary<string, Lazy<Task<LocalOcrResult>>>(StringComparer.Ordinal);

        public static Task<LocalOcrResult> TryRecognizeAsync(
            string imagePath,
            CancellationToken cancellationToken,
            int timeoutMs = DefaultTimeoutMs)
        {
            return TryRecognizeAsync(imagePath, null, null, cancellationToken, timeoutMs);
        }

        public static Task<LocalOcrResult> TryRecognizeAsync(
            string imagePath,
            string sellerNick,
            CancellationToken cancellationToken,
            int timeoutMs = DefaultTimeoutMs)
        {
            return TryRecognizeAsync(imagePath, sellerNick, null, cancellationToken, timeoutMs);
        }

        public static async Task<LocalOcrResult> TryRecognizeAsync(
            string imagePath,
            string sellerNick,
            string shopKey,
            CancellationToken cancellationToken,
            int timeoutMs = DefaultTimeoutMs)
        {
            var startedAt = DateTime.UtcNow;
            imagePath = (imagePath ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                return Failure("图片文件不存在", startedAt);

            long imageLength;
            try
            {
                imageLength = new FileInfo(imagePath).Length;
            }
            catch (Exception ex)
            {
                return Failure("读取图片信息失败: " + ex.Message, startedAt);
            }
            if (imageLength <= 0 || imageLength > MaxImageBytes)
                return Failure("图片大小不符合服务端OCR限制", startedAt);

            string sha256;
            try
            {
                sha256 = ComputeSha256(imagePath);
            }
            catch (Exception ex)
            {
                return Failure("计算图片哈希失败: " + ex.Message, startedAt);
            }

            var cached = TryReadCache(sha256);
            if (cached != null)
            {
                var cachedResult = new LocalOcrResult
                {
                    Success = true,
                    Text = Limit(cached.Text),
                    Confidence = cached.Confidence,
                    ElapsedMs = Math.Max(0, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds),
                    CacheHit = true,
                    Engine = cached.Engine,
                    Error = string.Empty,
                    ImageSha256 = sha256
                };
                // A cache hit is still a completed server-OCR result for this exact
                // buyer message. Re-enqueueing is safe because the durable job key is
                // ShopId + native message identity.
                VisionImageCacheService.OnOcrCompleted(imagePath, sellerNick, shopKey, cachedResult);
                return cachedResult;
            }

            // The cache is content-addressed, but the in-flight key also includes the authoritative
            // ShopId so two shops never share an authenticated OCR request or its failure state.
            var currentShop = ShopSettingsScope.Current;
            var scopeKey = !string.IsNullOrWhiteSpace(shopKey)
                ? shopKey.Trim()
                : (!string.IsNullOrWhiteSpace(sellerNick)
                    ? "seller:" + sellerNick.Trim()
                    : (currentShop != null && !string.IsNullOrWhiteSpace(currentShop.ShopId)
                        ? currentShop.ShopId
                        : "unscoped:" + Guid.NewGuid().ToString("N")));
            var inFlightKey = scopeKey + "|" + sha256;
            var candidate = new Lazy<Task<LocalOcrResult>>(
                () => RecognizeAndCacheAsync(imagePath, sellerNick, shopKey, sha256, timeoutMs),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var shared = InFlight.GetOrAdd(inFlightKey, candidate);
            var sharedTask = shared.Value;
            if (!ReferenceEquals(shared, candidate))
            {
                Log.Info("OCR同店同图请求合并，复用正在执行的服务端OCR任务: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                    + ", sha256=" + ShortHash(sha256));
            }

            RemoveInFlightWhenComplete(inFlightKey, shared, sharedTask);

            try
            {
                return await AwaitSharedTaskAsync(sharedTask, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelling a reply generation must not cancel an OCR job already started for a
                // durable image. The caller stops waiting; the shared request continues and caches
                // its result for the next vision/knowledge stage.
                return Failure("服务端OCR等待已取消；后台共享任务继续执行", startedAt, sha256);
            }
            catch (Exception ex)
            {
                return Failure("服务端OCR异常: " + ex.Message, startedAt, sha256);
            }
        }

        private static void RemoveInFlightWhenComplete(
            string inFlightKey,
            Lazy<Task<LocalOcrResult>> shared,
            Task<LocalOcrResult> sharedTask)
        {
            sharedTask.ContinueWith(
                _ =>
                {
                    Lazy<Task<LocalOcrResult>> current;
                    if (InFlight.TryGetValue(inFlightKey, out current) && ReferenceEquals(current, shared))
                    {
                        Lazy<Task<LocalOcrResult>> removed;
                        InFlight.TryRemove(inFlightKey, out removed);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static async Task<LocalOcrResult> RecognizeAndCacheAsync(
            string imagePath,
            string sellerNick,
            string shopKey,
            string sha256,
            int timeoutMs)
        {
            var startedAt = DateTime.UtcNow;
            var endpoint = ResolveControlPlaneEndpoint(sellerNick, shopKey);
            if (endpoint == null)
            {
                Log.ErrorWithMaxCount(
                    "服务端OCR未发起：当前ShopId无法解析本店控制面连接或令牌: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                    + ", sha256=" + ShortHash(sha256), 20);
                return Failure("未找到当前店铺可用的服务端控制面连接或令牌", startedAt, sha256);
            }

            try
            {
                var safeTimeout = Math.Max(1500, Math.Min(30000, timeoutMs));
                byte[] imageBytes;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None))
                {
                    timeout.CancelAfter(safeTimeout);
                    imageBytes = await ReadAllBytesAsync(imagePath, timeout.Token).ConfigureAwait(false);
                    using (var request = new HttpRequestMessage(HttpMethod.Post, NormalizeOcrUrl(endpoint.BaseUrl)))
                    using (var content = new ByteArrayContent(imageBytes))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
                        if (!string.IsNullOrWhiteSpace(endpoint.ShopId))
                        {
                            request.Headers.TryAddWithoutValidation("X-Shop-Id", endpoint.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Key", endpoint.ShopId);
                        }
                        request.Headers.TryAddWithoutValidation("Accept", "application/json");
                        request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot/server-ocr");
                        request.Headers.TryAddWithoutValidation("X-Image-Sha256", sha256);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        request.Content = content;
                        Log.Info("服务端OCR真实图片上传开始: bytes=" + imageBytes.LongLength
                            + ", sha256=" + ShortHash(sha256)
                            + ", endpointSource=" + endpoint.Source
                            + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopKey));

                        using (var response = await Http.SendAsync(
                            request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false))
                        {
                            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (!response.IsSuccessStatusCode)
                            {
                                Log.ErrorWithMaxCount("服务端OCR上传已到达服务端但响应失败: HTTP "
                                    + (int)response.StatusCode + ", bytes=" + imageBytes.LongLength
                                    + ", sha256=" + ShortHash(sha256), 20);
                                return Failure("服务端OCR HTTP " + (int)response.StatusCode + " " + LimitError(body), startedAt, sha256);
                            }

                            RemoteOcrResponse remote;
                            try
                            {
                                remote = JsonConvert.DeserializeObject<RemoteOcrResponse>(body);
                            }
                            catch (Exception ex)
                            {
                                return Failure("服务端OCR响应解析失败: " + ex.Message, startedAt, sha256);
                            }
                            if (remote == null || !remote.ok)
                                return Failure("服务端OCR返回无效结果", startedAt, sha256);
                            if (!string.IsNullOrWhiteSpace(remote.imageSha256)
                                && !string.Equals(remote.imageSha256, sha256, StringComparison.OrdinalIgnoreCase))
                                return Failure("服务端OCR图片哈希回执不一致", startedAt, sha256);

                            var result = new LocalOcrResult
                            {
                                Success = true,
                                Text = Limit(remote.text),
                                Confidence = Clamp(remote.confidence),
                                ElapsedMs = remote.elapsedMs > 0
                                    ? remote.elapsedMs
                                    : Math.Max(0, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds),
                                CacheHit = false,
                                Engine = string.IsNullOrWhiteSpace(remote.engine) ? "RapidOCR/ONNXRuntime" : remote.engine.Trim(),
                                Error = string.Empty,
                                ImageSha256 = sha256
                            };
                            TryWriteCache(result);
                            Log.Info("服务端OCR完成: sha256=" + ShortHash(sha256)
                                + ", chars=" + (result.Text == null ? 0 : result.Text.Length)
                                + ", confidence=" + result.Confidence.ToString("0.000", CultureInfo.InvariantCulture)
                                + ", elapsedMs=" + result.ElapsedMs
                                + ", cacheHit=false, endpointSource=" + endpoint.Source);
                            VisionImageCacheService.OnOcrCompleted(imagePath, sellerNick, shopKey, result);
                            return result;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return Failure("服务端OCR超时", startedAt, sha256);
            }
            catch (Exception ex)
            {
                return Failure("服务端OCR异常: " + ex.Message, startedAt, sha256);
            }
        }

        private static async Task<LocalOcrResult> AwaitSharedTaskAsync(
            Task<LocalOcrResult> task,
            CancellationToken cancellationToken)
        {
            if (task == null) return null;
            if (!cancellationToken.CanBeCanceled)
                return await task.ConfigureAwait(false);

            var cancellation = Task.Delay(Timeout.Infinite, cancellationToken);
            var completed = await Task.WhenAny(task, cancellation).ConfigureAwait(false);
            if (!ReferenceEquals(completed, task))
                throw new OperationCanceledException(cancellationToken);
            return await task.ConfigureAwait(false);
        }

        // OCR-to-text-AI fallback may reuse successful OCR evidence but must
        // NEVER restart a failed/504 inference immediately (which would queue
        // behind a still-running ONNX worker and double load).
        internal static LocalOcrResult TryGetCachedRecognition(string imagePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                    return null;
                var hash = ComputeSha256(imagePath);
                var cached = TryReadCache(hash);
                if (cached == null) return null;
                return new LocalOcrResult
                {
                    Success = true,
                    Text = Limit(cached.Text),
                    Confidence = cached.Confidence,
                    CacheHit = true,
                    ElapsedMs = 0,
                    Engine = cached.Engine,
                    ImageSha256 = hash,
                    Error = string.Empty
                };
            }
            catch { return null; }
        }

        public static string BuildPromptEvidence(LocalOcrResult result)
        {
            if (result == null || !result.Success || string.IsNullOrWhiteSpace(result.Text)) return string.Empty;
            return "\n\n[服务端OCR预识别，仅作辅助证据，可能存在错字；请以图片本身为准]\n"
                + Limit(result.Text)
                + "\n[OCR置信度=" + Clamp(result.Confidence).ToString("0.000", CultureInfo.InvariantCulture)
                + ", 引擎=" + (result.Engine ?? "server") + "]";
        }

        internal static bool IsServerOcrConfigured(string sellerNick, string shopKey)
        {
            return ResolveControlPlaneEndpoint(sellerNick, shopKey) != null;
        }

        private static ServerOcrEndpoint ResolveControlPlaneEndpoint(string sellerNick, string shopKey)
        {
            sellerNick = (sellerNick ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            try
            {
                var current = ShopSettingsScope.Current;
                ShopContext shop = null;
                if (shopKey.Length > 0)
                {
                    shop = ShopContextLocator.ResolveRuntimeByShopId(shopKey);
                    // The supplied ShopKey is the authoritative identity. Resolve and enter
                    // that exact scope even when another shop is the ambient AsyncLocal context.
                    if (shop == null
                        || !string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal))
                        return null;
                }
                else if (current != null)
                {
                    shop = current;
                }
                else if (sellerNick.Length > 0)
                {
                    // Seller nickname is only a compatibility lookup. Ambiguous nicknames
                    // must fail closed; runtime OCR callers pass the authoritative ShopId.
                    shop = ShopContextLocator.ResolveRuntimeBySellerNick(sellerNick);
                }

                if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)
                    || (shopKey.Length == 0 && sellerNick.Length > 0
                        && !string.Equals((shop.SellerNick ?? string.Empty).Trim(), sellerNick, StringComparison.Ordinal))
                    || (shopKey.Length > 0
                        && !string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)))
                    return null;

                using (ShopSettingsScope.Enter(shop, false))
                {
                    // OCR is a control-plane capability, not an AI provider. Reuse the same
                    // per-shop connection/token that Web sync, rules and update channels use.
                    // This avoids requiring a fake "服务端控制面" AI endpoint.
                    try
                    {
                        var connection = new ShopControlPlaneConnectionStore(shop, new ShopScopedPathProvider());
                        string token;
                        string error;
                        var serverUrl = connection.GetServerUrl();
                        if (!string.IsNullOrWhiteSpace(serverUrl)
                            && connection.TryGetToken(out token, out error)
                            && !string.IsNullOrWhiteSpace(token))
                        {
                            return new ServerOcrEndpoint
                            {
                                BaseUrl = serverUrl,
                                ApiKey = token.Trim(),
                                ShopId = shop.ShopId,
                                Source = "shop-control-plane"
                            };
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Info("服务端OCR读取店铺控制面连接失败，尝试店铺隔离的兼容端点: " + LimitError(ex.Message));
                    }

                    // Backward compatibility remains shop-scoped; never fall back to another
                    // shop's ambient/global endpoint when identity cannot be resolved.
                    var endpoints = AiEndpointStore.GetEnabledEndpoints();
                    if (endpoints == null || endpoints.Count == 0) return null;
                    var endpoint = endpoints.FirstOrDefault(x => x != null
                        && x.Type == "服务端控制面"
                        && !string.IsNullOrWhiteSpace(x.BaseUrl)
                        && !string.IsNullOrWhiteSpace(x.ApiKey));
                    if (endpoint == null) return null;
                    return new ServerOcrEndpoint
                    {
                        BaseUrl = endpoint.BaseUrl,
                        ApiKey = endpoint.ApiKey,
                        ShopId = shop.ShopId,
                        Source = "legacy-ai-endpoint"
                    };
                }
            }
            catch (Exception ex)
            {
                Log.Info("服务端OCR读取店铺控制面连接失败，已fail-closed: " + LimitError(ex.Message));
                return null;
            }
        }

        private static string NormalizeOcrUrl(string baseUrl)
        {
            var value = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            var suffixes = new[] { "/chat/completions", "/responses", "/embeddings", "/api/runtime/v1/ocr" };
            foreach (var suffix in suffixes)
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value.Substring(0, value.Length - suffix.Length).TrimEnd('/');
                    break;
                }
            }
            if (value.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - 3).TrimEnd('/');
            }
            return value + "/api/runtime/v1/ocr";
        }

        private static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                if (stream.Length > MaxImageBytes) throw new IOException("图片超过OCR上传限制");
                var buffer = new byte[stream.Length];
                var offset = 0;
                while (offset < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, cancellationToken).ConfigureAwait(false);
                    if (read <= 0) throw new EndOfStreamException("图片读取不完整");
                    offset += read;
                }
                return buffer;
            }
        }

        private static LocalOcrCacheEnvelope TryReadCache(string sha256)
        {
            try
            {
                var path = GetCachePath(sha256);
                if (!File.Exists(path)) return null;
                var envelope = JsonConvert.DeserializeObject<LocalOcrCacheEnvelope>(File.ReadAllText(path, Encoding.UTF8));
                if (envelope == null || !string.Equals(envelope.ImageSha256, sha256, StringComparison.OrdinalIgnoreCase)) return null;
                if (envelope.CreatedAtUtc == default(DateTime) || DateTime.UtcNow - envelope.CreatedAtUtc > CacheTtl)
                {
                    try { File.Delete(path); } catch { }
                    return null;
                }
                Log.Info("OCR缓存命中: sha256=" + ShortHash(sha256));
                return envelope;
            }
            catch
            {
                return null;
            }
        }

        private static void TryWriteCache(LocalOcrResult result)
        {
            if (result == null || !result.Success || string.IsNullOrWhiteSpace(result.ImageSha256)) return;
            try
            {
                var path = GetCachePath(result.ImageSha256);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var envelope = new LocalOcrCacheEnvelope
                {
                    ImageSha256 = result.ImageSha256,
                    CreatedAtUtc = DateTime.UtcNow,
                    Text = Limit(result.Text),
                    Confidence = Clamp(result.Confidence),
                    Engine = result.Engine
                };
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(envelope), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            catch
            {
            }
        }

        private static string GetCachePath(string sha256)
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QianniuAiBot",
                "ocr-cache");
            return Path.Combine(root, sha256 + ".json");
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string Limit(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (value.Length <= MaxEvidenceChars) return value;
            return value.Substring(0, MaxEvidenceChars) + "…";
        }

        private static string LimitError(string value)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= 500 ? value : value.Substring(0, 500) + "…";
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0d;
            return Math.Max(0d, Math.Min(1d, value));
        }

        private static string ShortHash(string sha256)
        {
            if (string.IsNullOrWhiteSpace(sha256)) return string.Empty;
            return sha256.Length <= 12 ? sha256 : sha256.Substring(0, 12);
        }

        private static LocalOcrResult Failure(string error, DateTime startedAt, string sha256 = null)
        {
            Log.Info("服务端OCR跳过/失败: " + LimitError(error));
            return new LocalOcrResult
            {
                Success = false,
                Text = string.Empty,
                Confidence = 0d,
                ElapsedMs = Math.Max(0, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds),
                CacheHit = false,
                Engine = "RapidOCR/ONNXRuntime",
                Error = error ?? string.Empty,
                ImageSha256 = sha256 ?? string.Empty
            };
        }

        private static HttpClient CreateHttpClient()
        {
            var http = new HttpClient();
            http.Timeout = Timeout.InfiniteTimeSpan;
            return http;
        }
    }
}
