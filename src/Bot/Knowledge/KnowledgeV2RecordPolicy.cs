using Bot.ChromeNs;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Bot.Knowledge
{
    // Null values mean "not configured"; they never imply a hidden business restriction.
    // ShopId/buyer/session identity and physical send validation remain platform boundaries.
    public sealed class KnowledgeV2RecordPolicy
    {
        public int Version { get; set; }
        public string Scope { get; set; }
        public bool? RequireManualReview { get; set; }
        public bool? AllowAutoDirectReply { get; set; }
        public bool? AllowSemanticMatch { get; set; }
        public bool? AllowContextInheritance { get; set; }
        public string RiskLevel { get; set; }
        public string ConflictAction { get; set; }
        public string StrategyScope { get; set; }
        public string StrategyTargetId { get; set; }
        public bool? RequireProductMatch { get; set; }
        public bool? RequireOrderMatch { get; set; }
        public bool? RequireConditions { get; set; }
        public bool? RequireImageEvidence { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public List<string> RequiredImageKnowledgeIds { get; set; }
        public double? MinSemanticScore { get; set; }
        public double? MinConfidence { get; set; }

        [JsonExtensionData]
        internal IDictionary<string, JToken> UnknownFields { get; set; }

        internal bool IsValid()
        {
            var strategyScope = string.IsNullOrEmpty(StrategyScope) ? "shop_default" : StrategyScope;
            var hasTarget = !string.IsNullOrWhiteSpace(StrategyTargetId);
            var validStrategyTarget = strategyScope == "shop_default"
                ? !hasTarget
                : (strategyScope == "product" || strategyScope == "category")
                    && hasTarget && StrategyTargetId.Length <= 160
                    && StrategyTargetId == StrategyTargetId.Trim();
            return Version == 1 && (string.IsNullOrEmpty(Scope) || Scope == "general")
                && (strategyScope == "shop_default" || strategyScope == "product" || strategyScope == "category")
                && validStrategyTarget
                && string.IsNullOrEmpty(ConflictAction) && string.IsNullOrEmpty(RiskLevel)
                && (UnknownFields == null || UnknownFields.Count == 0)
                && IsScore(MinSemanticScore) && IsScore(MinConfidence)
                && (RequiredImageKnowledgeIds == null || (RequiredImageKnowledgeIds.Count <= 32
                    && RequiredImageKnowledgeIds.All(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 160 && x == x.Trim())));
        }

        private static bool IsScore(double? value)
        {
            return !value.HasValue || (!double.IsNaN(value.Value) && value.Value >= 0 && value.Value <= 1);
        }

        internal static KnowledgeV2RecordPolicy Copy(KnowledgeV2RecordPolicy policy)
        {
            return policy == null ? GeneralDefault() : JsonConvert.DeserializeObject<KnowledgeV2RecordPolicy>(JsonConvert.SerializeObject(policy));
        }

        internal static bool TryResolveEffectivePolicy(
            KnowledgeV2Record record, KnowledgeV2Query query,
            out KnowledgeV2RecordPolicy effectivePolicy, out string reason)
        {
            effectivePolicy = null;
            reason = string.Empty;
            if (record == null || query == null || string.IsNullOrWhiteSpace(query.StrategyShopId)
                || query.StrategyRules == null || !string.IsNullOrWhiteSpace(query.StrategyRulesLoadError))
            {
                reason = "店铺策略快照不可用，拒绝使用宽松默认值";
                return false;
            }
            var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in record.ProductIds ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(id)) products.Add(id.Trim());
            foreach (var entity in (record.Entities ?? new List<string>())
                .Concat(query.Entities ?? new List<string>()))
            {
                if (string.IsNullOrWhiteSpace(entity)) continue;
                if (entity.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    products.Add(entity.Substring("product:".Length).Trim());
                else if (entity.StartsWith("category:", StringComparison.OrdinalIgnoreCase))
                    categories.Add(entity.Substring("category:".Length).Trim());
            }
            // A product ID may imply a category rule only through the exact
            // ShopId-scoped seller catalog. If a category rule exists but any
            // product cannot be resolved unambiguously, fail closed instead of
            // silently skipping that category policy.
            if (query.StrategyRules.Any(x => x != null && x.Enabled && x.Scope == "category")
                && products.Count > 0)
            {
                List<string> resolvedCategories;
                bool complete;
                try
                {
                    complete = ShopProductCatalogService.TryResolveCategoryIdsForShopId(
                        query.StrategyShopId, products, out resolvedCategories);
                }
                catch
                {
                    reason = "商品类目目录读取失败，拒绝绕过类目策略";
                    return false;
                }
                if (!complete)
                {
                    reason = "商品未能映射到唯一的本店权威类目，拒绝绕过类目策略";
                    return false;
                }
                foreach (var categoryId in resolvedCategories)
                {
                    categories.Add(categoryId);
                    var entity = "category:" + categoryId;
                    if (!query.Entities.Contains(entity, StringComparer.Ordinal))
                        query.Entities.Add(entity);
                }
            }

            var resolved = KnowledgeV2StrategyResolver.Resolve(
                query.StrategyShopId, record.Policy, products, categories, query.StrategyRules);
            if (resolved == null || !resolved.IsValid || resolved.Policy == null)
            {
                reason = resolved == null ? "策略解析未返回结果" : resolved.RejectionReason;
                return false;
            }
            effectivePolicy = resolved.Policy;
            return true;
        }

        internal static bool AllowsAutomaticUse(KnowledgeV2Record record, KnowledgeV2Query query, out string reason)
        {
            reason = string.Empty;
            KnowledgeV2RecordPolicy policy;
            if (!TryResolveEffectivePolicy(record, query, out policy, out reason)) return false;
            if (policy == null || !policy.IsValid())
            { reason = "知识策略格式无效或版本不受支持"; return false; }
            if (policy.RequireManualReview == true || policy.AllowAutoDirectReply == false)
            { reason = "知识策略要求人工处理"; return false; }
            if (policy.RequireOrderMatch == true)
            {
                var boundProducts = KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds);
                if (!query.PolicyOrderVerified || (boundProducts.Count > 0
                    && !boundProducts.Contains(query.PolicyOrderItemId ?? string.Empty, StringComparer.OrdinalIgnoreCase)))
                { reason = "知识策略要求匹配当前已核验订单"; return false; }
            }
            if (policy.RequireImageEvidence == true)
            {
                var expected = policy.RequiredImageKnowledgeIds != null && policy.RequiredImageKnowledgeIds.Count > 0
                    ? policy.RequiredImageKnowledgeIds : record.EvidenceImageKnowledgeIds;
                if (expected == null || expected.Count == 0 || string.IsNullOrEmpty(query.PolicyVerifiedImageId)
                    || !expected.Contains(query.PolicyVerifiedImageId, StringComparer.Ordinal))
                { reason = "知识策略要求匹配当前已核验图片知识ID"; return false; }
            }
            if (policy.AllowContextInheritance == false && (query.ContextDependent || !string.IsNullOrEmpty(query.WorkingMemoryReason)))
            { reason = "知识策略不允许继承会话上下文"; return false; }
            if (policy.AllowSemanticMatch == false)
            {
                var question = (!string.IsNullOrWhiteSpace(query.IndependentQuestion) ? query.IndependentQuestion
                    : !string.IsNullOrWhiteSpace(query.UserOriginal) ? query.UserOriginal : query.Original ?? string.Empty).Trim();
                if (question.Length == 0 || !(record.Aliases ?? new List<string>()).Concat(new[] { record.Title })
                    .Any(x => string.Equals(question, (x ?? string.Empty).Trim(), StringComparison.Ordinal)))
                { reason = "知识策略仅允许精确问法"; return false; }
            }
            if (policy.RequireProductMatch == true)
            {
                var products = KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds);
                var queried = KnowledgeEngineV2Semantics.NormalizeProductIds((query.Entities ?? new List<string>())
                    .Where(x => x != null && x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)));
                if (products.Count == 0 || queried.Count == 0 || queried.Any(x => !products.Contains(x, StringComparer.OrdinalIgnoreCase)))
                { reason = "知识策略要求明确匹配已配置商品"; return false; }
            }
            if (policy.RequireConditions == true && !(record.Conditions ?? new List<string>())
                .Concat(record.RequiredContext ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x)))
            { reason = "知识策略要求适用条件，但尚未配置"; return false; }
            return true;
        }

        // Administrative preflight only: these are missing configuration
        // dependencies, not evidence that a live buyer query satisfies a policy.
        internal static List<string> GetConfigurationWarnings(KnowledgeV2Record record, KnowledgeV2RecordPolicy policy)
        {
            var warnings = new List<string>();
            if (record == null || policy == null) return warnings;
            if (!policy.IsValid())
            {
                warnings.Add("策略格式或版本无效");
                return warnings;
            }

            if (policy.RequireProductMatch == true
                && KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds).Count == 0)
                warnings.Add("要求商品匹配，但未绑定商品ID");

            if (policy.RequireConditions == true && !(record.Conditions ?? new List<string>())
                .Concat(record.RequiredContext ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x)))
                warnings.Add("要求适用条件，但未填写条件或必要上下文");

            if (policy.RequireImageEvidence == true)
            {
                var imageIds = policy.RequiredImageKnowledgeIds != null && policy.RequiredImageKnowledgeIds.Count > 0
                    ? policy.RequiredImageKnowledgeIds : record.EvidenceImageKnowledgeIds;
                if (imageIds == null || !imageIds.Any(x => !string.IsNullOrWhiteSpace(x)))
                    warnings.Add("要求图片核验，但未关联图片知识ID");
            }
            return warnings;
        }

        // Explicit per-record floors override shop-wide defaults; absent values
        // inherit them. The caller still applies independent semantic, conflict,
        // risk, identity and physical-send gates.
        internal static double EffectiveMinSemanticScore(KnowledgeV2RecordPolicy policy, double fallback)
        {
            return policy != null && policy.MinSemanticScore.HasValue
                ? policy.MinSemanticScore.Value : fallback;
        }

        internal static double EffectiveMinConfidence(KnowledgeV2RecordPolicy policy, double fallback)
        {
            return policy != null && policy.MinConfidence.HasValue
                ? policy.MinConfidence.Value : fallback;
        }

        internal static string ScoreRejectionReason(KnowledgeV2RecordPolicy policy, double score, double confidence)
        {
            if (policy == null) return string.Empty;
            if (policy.MinSemanticScore.HasValue && score < policy.MinSemanticScore.Value)
                return "知识策略语义匹配分数不足";
            if (policy.MinConfidence.HasValue && confidence < policy.MinConfidence.Value)
                return "知识策略候选置信度不足";
            return string.Empty;
        }

        public static KnowledgeV2RecordPolicy GeneralDefault()
        {
            return new KnowledgeV2RecordPolicy
            {
                Version = 1,
                Scope = "general",
                StrategyScope = "shop_default"
                // Nullable restrictions remain unset. This is essential for
                // shop/product/category inheritance: a general record must not
                // accidentally override an explicit shop-level false with true.
            };
        }
    }

    internal static class KnowledgeV2PolicyJson
    {
        public static string Serialize(KnowledgeV2RecordPolicy policy)
        {
            return policy == null ? null : JsonConvert.SerializeObject(policy, Formatting.None);
        }

        public static KnowledgeV2RecordPolicy Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var policy = JsonConvert.DeserializeObject<KnowledgeV2RecordPolicy>(json);
                if (policy != null) return policy;
            }
            catch (JsonException) { }
            // A damaged persisted policy must not silently become unrestricted.
            return new KnowledgeV2RecordPolicy { Version = -1, RequireManualReview = true };
        }
    }
}
