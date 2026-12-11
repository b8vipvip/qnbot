from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_ai_unavailable_fallback_cooldown_is_shop_configured_and_defaults_to_five_minutes():
    settings = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    assert "AiUnavailableFallbackCooldownMinutes" in settings
    assert "DefaultAiUnavailableFallbackCooldownMinutes = 5" in settings
    assert "AiUnavailableFallbackCooldownMinutes = DefaultAiUnavailableFallbackCooldownMinutes" in settings
    assert "Math.Max(0, Math.Min(1440, aiUnavailableFallbackCooldown))" in settings
    assert '"AI不可用兜底发送间隔(分钟)"' in settings
    assert "0表示不限制发送间隔" in settings


def test_ai_unavailable_fallback_only_replies_to_substantive_buyer_inquiries():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    helper = source[
        source.index("private static bool IsEligibleForAiUnavailableFallback"):
        source.index("private static string TryResolveAutoRuleFallback")
    ]
    assert "ParallelReplyRelevanceGate.IsGreetingOnly(question)" in helper
    assert "NonSubstantiveAiUnavailableFallbackMessages.Contains(compact)" in helper
    assert r'Regex.IsMatch(question, @"^[\s\p{P}\p{S}\d]+$")' in helper
    assert "AiUnavailableFallbackInquiryCues.Any" in helper
    assert "return decision != null && decision.Matched;" in helper
    fallback = source[
        source.index("private static string TryResolveAutoRuleFallback"):
        source.index("internal static bool IsV2OfflineFallbackCurrent")
    ]
    assert "IsEligibleForAiUnavailableFallback(question, decision)" in fallback
    assert "当前消息不是需要兜底答复的有效咨询，已跳过" in fallback


def test_cooldown_is_per_shop_buyer_durable_and_committed_only_after_delivery_or_indeterminate_send():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    assert 'GetStateRoot(shop)' in service
    assert 'CrossProcessAtomicStateFile.Acquire(' in service
    assert 'ai-unavailable-fallback-cooldowns.json' in service
    assert 'LastSentUtcTicks' in service
    assert 'NormalizeIdentity(seller)' in service
    assert 'NormalizeIdentity(buyer)' in service
    assert 'if (delivered || indeterminate)' in service
    assert 'if (aiUnavailableFallbackUsed)' in pipeline
    assert 'AiUnavailableFallbackThrottleService.TryReserveForShopKey(' in pipeline
    assert 'AiUnavailableFallbackThrottleService.Complete(' in pipeline
    assert 'sendOk, sendIndeterminate' in pipeline
    assert 'AiUnavailableFallbackThrottleService.TryReserveForShopKey(' in vision
    assert 'AiUnavailableFallbackThrottleService.Complete(' in vision


def test_ai_budget_timeout_uses_fallback_but_local_exceptions_and_explicit_cancellation_do_not():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert '"ai_total_budget_exhausted"' in source
    assert '"ai_pipeline_exception"' not in source
    timeout = source[
        source.index('catch (OperationCanceledException)', source.index('var answerTask = StreamingBuyerAnswerService.GetAnswerAsync')):
        source.index('catch (Exception ex)', source.index('var answerTask = StreamingBuyerAnswerService.GetAnswerAsync'))
    ]
    assert 'lease.IsCurrent && !lease.CancellationToken.IsCancellationRequested' in timeout
    assert 'TryResolveAiUnavailableFallback(' in timeout
    assert '当前回复任务已被显式失效，答案不会发送' in timeout
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    assert '"vision_ai_pipeline_exception"' not in vision
    assert '"vision_ai_upstream_unavailable"' in vision
    assert 'result.AiUpstreamUnavailable' in vision
    assert 'generationCts.IsCancellationRequested' in timeout


def test_configured_notice_uses_raw_buyer_messages_and_never_enters_duplicate_rewriter():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    dedup = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert 'fallbackQuestion ?? question' in pipeline
    assert '() => requiresFinalFactValidation = true, burst.CombinedQuestion' in pipeline
    assert 'var timeoutQuestion = burst.CombinedQuestion' in pipeline
    assert 'ValidateConfiguredOutageFallback(' in pipeline and 'ValidateConfiguredOutageFallback(' in vision
    method = dedup[dedup.index('internal static ReplyDeduplicationResult ValidateConfiguredOutageFallback'):dedup.index('internal static ReplyDeduplicationResult EnsureWorkflowReplyDistinct')]
    assert 'PreSendAnswerValidator.Validate(' in method
    assert 'TryGetLastDelivered(' not in method and 'Regenerate(' not in method
    assert 'if (!configuredOutageNotice && IsTooGeneric' in validator
    assert 'HasTransactionalPromise(answer)' in validator
    assert 'HasUnverifiedProductConclusion(scopedQuestion' in validator


def test_cooldown_reservation_rechecked_at_send_and_active_stamps_not_evicted():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    assert 'TrimForCapacity' not in service
    assert 'entry.ReservationExpiresUtcTicks <= now' in service
    for source in (pipeline, vision):
        guard = source[source.index('Func<bool> preSendGuard = () =>'):source.index('bool sendOk;', source.index('Func<bool> preSendGuard = () =>'))]
        assert 'IsConfiguredOutageFallbackCurrent(' in guard
        assert 'AiUnavailableFallbackThrottleService.Renew(' in guard


def test_vision_outage_classification_distinguishes_local_timeout_and_preserves_valid_answer():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    execute = source[source.index("public async Task<VisionRequestResult> ExecuteAsync"):source.index("private async Task<VisionRequestResult> TryOcrTextAiFallbackAsync")]
    assert execute.index("_resolver.ResolveAsync") < execute.index("providerCallInProgress = true;")
    assert execute.index("LocalOcrService.TryRecognizeAsync") < execute.index("providerCallInProgress = true;")
    assert 'if (cancellationToken.IsCancellationRequested) throw;' in execute
    assert 'Fail(providerCallInProgress ? "视觉 API 超时" : "视觉图片准备或OCR超时", providerCallInProgress)' in execute
    assert 'Fail("视觉 API 异常：" + SafeText(ex.Message), providerCallInProgress)' in execute
    assert "providerCallInProgress && ex is HttpRequestException" not in execute
    assert '视觉结构化语义修复失败，保留首次有效回答' in execute


def test_vision_http_408_is_classified_as_retryable_upstream_unavailability():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    call = source[source.index("private async Task<VisionRequestResult> CallVisionAsync"):source.index("internal static bool CanSendCurrentAnswer")]
    assert "HttpStatusCode.RequestTimeout" in call
    assert "if (value == 408) return \"上游请求超时\";" in source
    retry = source[source.index("private static bool IsRetryable"):source.index("private static string Classify")]
    assert 'error.Contains("408")' in retry


def test_all_http_5xx_vision_provider_failures_are_retryable_across_endpoints():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    retry = source[source.index("private static bool IsRetryable"):source.index("private static string Classify")]
    classify = source[source.index("private static string Classify"):source.index("private static string SafeText")]
    assert 'error.Contains("上游服务异常")' in retry
    assert "value >= 500 && value <= 599" in classify


def test_vision_auth_permission_and_missing_model_errors_try_other_configured_endpoints():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    call = source[source.index("private async Task<VisionRequestResult> CallVisionAsync"):source.index("internal static bool CanSendCurrentAnswer")]
    retry = source[source.index("private static bool IsRetryable"):source.index("private static string Classify")]
    assert "HttpStatusCode.Forbidden" in call and "HttpStatusCode.NotFound" in call
    assert 'error.Contains("鉴权失败")' in retry
    assert 'error.Contains("权限拒绝")' in retry
    assert 'error.Contains("模型或路径不存在")' in retry


def test_empty_or_malformed_vision_provider_responses_fail_over_and_trigger_outage_classification():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    execute = source[source.index("public async Task<VisionRequestResult> ExecuteAsync"):source.index("private async Task<VisionRequestResult> TryOcrTextAiFallbackAsync")]
    retry = source[source.index("private static bool IsRetryable"):source.index("private static string Classify")]
    assert 'return Fail("返回内容为空", true);' in source
    assert 'error.Contains("返回内容为空")' in retry
    assert 'Fail("视觉 API 异常：" + SafeText(ex.Message), providerCallInProgress)' in execute
    call = execute.index("var result = await CallVisionAsync")
    assert execute.rindex("providerCallInProgress = true;", 0, call) < call
    assert execute.index("providerCallInProgress = false;", call) > call
    assert "providerCallInProgress" in execute[execute.index("catch (Exception ex)"):]


def test_cooldown_state_loss_cannot_be_misread_as_a_first_run():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    load = service[service.index("private static bool TryLoad"):service.index("private static bool TrySave")]
    save = service[service.index("private static bool TrySave"):service.index("private static StateDocument NewDocument")]
    assert "TryGetFilePresence(path, out stateExists)" in load
    assert 'TryGetFilePresence(path + ".initialized", out markerExists)' in load
    assert 'TryGetFilePresence(path + ".bak", out backupExists)' in load
    assert "if (markerExists || backupExists) return false;" in load
    assert "EnsureStateMarker(path, out markerError)" in load
    assert "EnsureStateMarker(path, out error)" in save
    assert 'marker, "schema=" + SchemaVersion' in service


def test_vision_upstream_outage_can_fall_back_to_verified_cached_ocr_text_only():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    execute = source[source.index("public async Task<VisionRequestResult> ExecuteAsync"):source.index("private async Task<VisionRequestResult> TryOcrTextAiFallbackAsync")]
    fallback = execute[execute.index("if (last != null && last.AiUpstreamUnavailable"):]
    assert "TryOcrTextAiFallbackAsync(" in fallback
    assert "knowledgeV2ContextAddon, localDecision" in fallback
    assert "if (textFallback != null)" in fallback
    assert "return textFallback;" in fallback
    assert "cancellationToken.IsCancellationRequested" in fallback
    ocr = source[source.index("private async Task<VisionRequestResult> TryOcrTextAiFallbackAsync"):source.index("private static string BuildScopedTimelineText")]
    assert "LocalOcrService.TryGetCachedRecognition" in ocr
    assert "ocr.Confidence < 0.88" in ocr
    assert "text-only-OCR-evidence" in ocr


def test_ocr_text_fallback_does_not_swallow_explicit_cancellation():
    source = read("src/Bot/ChromeNs/VisionRequestService.cs")
    fallback = source[source.index("private async Task<VisionRequestResult> TryOcrTextAiFallbackAsync"):source.index("private static string BuildScopedTimelineText")]
    assert "catch (OperationCanceledException) { throw; }" in fallback
    assert "catch (OperationCanceledException) { return null; }" not in fallback


def test_cooldown_file_presence_errors_fail_closed_instead_of_becoming_first_run():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    load = service[service.index("private static bool TryLoad"):service.index("private static bool TrySave")]
    presence = service[service.index("private static bool TryGetFilePresence"):service.index("private static bool TrySave")]
    assert "TryGetFilePresence(path, out stateExists)" in load
    assert 'TryGetFilePresence(path + ".initialized", out markerExists)' in load
    assert 'TryGetFilePresence(path + ".bak", out backupExists)' in load
    assert "catch (FileNotFoundException)" in presence
    assert "catch (DirectoryNotFoundException)" in presence
    assert "catch (Exception ex)" in presence
    assert "return false;" in presence
    assert 'File.Exists(path + ".initialized")' not in load


def test_expired_fallback_reservation_is_treated_as_indeterminate_delivery():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    reserve = service[
        service.index("var hasEntry = state.Entries.TryGetValue"):
        service.index("var reservationId = Guid.NewGuid()")
    ]
    assert "entry.ReservationExpiresUtcTicks <= 0" in reserve
    assert 'reason = "reservation_state_invalid"' in reserve
    assert "entry.LastSentUtcTicks = Math.Max(" in reserve
    assert "entry.LastSentUtcTicks, entry.ReservationExpiresUtcTicks" in reserve
    assert reserve.index("entry.LastSentUtcTicks = Math.Max(") < reserve.index("entry.ReservationId = string.Empty")
    assert "TimeSpan.FromMinutes(cooldownMinutes).Ticks" in reserve


def test_prune_preserves_expired_or_malformed_send_reservations_until_safe_admission_check():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    prune = service[service.index("private static void Prune"):service.index("private static string NormalizeIdentity")]
    assert "if (!string.IsNullOrWhiteSpace(entry.ReservationId))" in prune
    assert "if (entry.ReservationExpiresUtcTicks <= 0)" in prune
    assert "entry.LastSentUtcTicks = Math.Max(" in prune
    assert "entry.LastSentUtcTicks, entry.ReservationExpiresUtcTicks" in prune
    assert prune.index("entry.LastSentUtcTicks = Math.Max(") < prune.index("entry.ReservationId = string.Empty")
    assert "else if (entry.ReservationExpiresUtcTicks > 0)" in prune
    assert prune.index("else if (entry.ReservationExpiresUtcTicks > 0)") < prune.rindex("state.Entries.Remove(pair.Key)")


def test_cooldown_lease_operations_fail_closed_when_lock_acquisition_returns_null():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    assert service.count("using (var lease = CrossProcessAtomicStateFile.Acquire(") == 3
    assert service.count("if (lease == null || !lease.Acquired") == 3
    renew = service[service.index("internal static bool Renew"):service.index("internal static void Complete")]
    complete = service[service.index("internal static void Complete"):service.index("private static bool TryLoad")]
    assert "lease == null || !lease.Acquired" in renew
    assert "lease == null || !lease.Acquired" in complete
    assert "保留发送租约直到自动过期" in complete

def test_corrupt_cooldown_entries_fail_closed_without_discarding_buyer_state():
    source = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    load = source.split("private static bool TryLoad(", 1)[1].split("private static bool TryGetFilePresence", 1)[0]
    assert "loaded.Entries.Any(" in load
    assert "x.Value == null" in load
    assert "x.Value.LastSentUtcTicks < 0" in load
    assert "x.Value.ReservationExpiresUtcTicks > DateTime.MaxValue.Ticks" in load
    assert "loaded.Entries.Where(" not in load
