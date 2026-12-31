using System;
using System.Collections.Generic;
using System.Linq;

namespace Bot.Knowledge
{
    // Strategy rules are shop-owned configuration records. They are deliberately
    // separate from KnowledgeV2Record so a product/category policy can be revised
    // without rewriting every knowledge row.
    internal sealed class KnowledgeV2StrategyRule
    {
        public string ShopId { get; set; }
        public string Scope { get; set; }
        public string TargetId { get; set; }
        public long Revision { get; set; }
        public bool Enabled { get; set; }
        public KnowledgeV2RecordPolicy Policy { get; set; }
    }

    internal sealed class KnowledgeV2ResolvedStrategy
    {
        public KnowledgeV2RecordPolicy Policy { get; set; }
        public string SourceScope { get; set; }
        public string SourceTargetId { get; set; }
        public long Revision { get; set; }
        public bool IsValid { get; set; }
        public string RejectionReason { get; set; }
    }

    internal static class KnowledgeV2StrategyResolver
    {
        // Priority is explicit and stable: record > product > category > shop.
        // GeneralDefault is the final base and contributes no additional gates.
        internal static KnowledgeV2ResolvedStrategy Resolve(
            string shopId,
            KnowledgeV2RecordPolicy recordOverride,
            IEnumerable<string> productIds,
            IEnumerable<string> categoryIds,
            IEnumerable<KnowledgeV2StrategyRule> rules)
        {
            shopId = (shopId ?? string.Empty).Trim();
            if (shopId.Length == 0)
                return Invalid("策略解析缺少稳定 ShopId");

            var shopRules = (rules ?? Enumerable.Empty<KnowledgeV2StrategyRule>())
                .Where(x => x != null && x.Enabled
                    && string.Equals((x.ShopId ?? string.Empty).Trim(),
                        shopId, StringComparison.Ordinal)).ToList();
            // Corrupt configuration for this shop is not silently ignored just
            // because its target does not match this particular buyer message.
            foreach (var candidate in shopRules)
            {
                if (candidate.Revision <= 0 || (candidate.Scope != "shop_default"
                    && candidate.Scope != "product" && candidate.Scope != "category")
                    || (candidate.Scope == "shop_default"
                        ? !string.IsNullOrEmpty(candidate.TargetId)
                        : string.IsNullOrWhiteSpace(candidate.TargetId))
                    || candidate.Policy == null || !candidate.Policy.IsValid()
                    || !string.Equals(string.IsNullOrEmpty(candidate.Policy.StrategyScope)
                        ? "shop_default" : candidate.Policy.StrategyScope, candidate.Scope, StringComparison.Ordinal)
                    || !string.Equals(candidate.Policy.StrategyTargetId ?? string.Empty,
                        candidate.TargetId ?? string.Empty, StringComparison.Ordinal))
                    return Invalid("店铺策略配置无效或范围标识不一致，拒绝回退到宽松默认值");
            }

            var candidates = shopRules.Where(x => x.Scope == "shop_default"
                    || (x.Scope == "category" && Contains(categoryIds, x.TargetId))
                    || (x.Scope == "product" && Contains(productIds, x.TargetId)))
                .ToList();

            // A message can mention multiple products/categories. If more than one
            // rule at the same level matches, there is no principled winner.
            // Do not let lexical ordering silently choose a business policy.
            var ambiguousLevel = candidates.GroupBy(x => x.Scope, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1);
            if (ambiguousLevel != null)
                return Invalid("当前消息匹配到多个同层策略，拒绝猜测");

            var ordered = candidates.OrderBy(x => ScopePriority(x.Scope))
                .ThenBy(x => x.TargetId, StringComparer.Ordinal).ToList();
            var effective = KnowledgeV2RecordPolicy.GeneralDefault();
            foreach (var rule in ordered) Merge(effective, rule.Policy);

            if (recordOverride != null)
            {
                if (!recordOverride.IsValid()) return Invalid("单条知识覆盖策略无效");
                if ((!string.IsNullOrEmpty(recordOverride.StrategyScope)
                        && recordOverride.StrategyScope != "shop_default")
                    || !string.IsNullOrEmpty(recordOverride.StrategyTargetId))
                    return Invalid("单条知识覆盖策略必须使用记录自身范围，不能伪装成店铺/商品/分类策略");
                Merge(effective, recordOverride);
            }

            var source = recordOverride != null ? "record"
                : ordered.Count == 0 ? "general" : ordered[ordered.Count - 1].Scope;
            var sourceRule = ordered.LastOrDefault();
            return new KnowledgeV2ResolvedStrategy
            {
                Policy = effective,
                SourceScope = source,
                SourceTargetId = source == "record" ? string.Empty
                    : sourceRule == null ? string.Empty : sourceRule.TargetId ?? string.Empty,
                Revision = source == "record" ? 0 : sourceRule == null ? 0 : sourceRule.Revision,
                IsValid = true,
                RejectionReason = string.Empty
            };
        }

        private static int ScopePriority(string scope)
        {
            switch (scope)
            {
                case "shop_default": return 1;
                case "category": return 2;
                case "product": return 3;
                default: return 0;
            }
        }

        private static bool Contains(IEnumerable<string> values, string target)
        {
            return !string.IsNullOrWhiteSpace(target) && (values ?? Enumerable.Empty<string>())
                .Any(x => string.Equals((x ?? string.Empty).Trim(), target, StringComparison.Ordinal));
        }

        private static KnowledgeV2ResolvedStrategy Invalid(string reason)
        {
            return new KnowledgeV2ResolvedStrategy
            {
                Policy = new KnowledgeV2RecordPolicy { Version = -1, RequireManualReview = true },
                IsValid = false,
                RejectionReason = reason
            };
        }

        // Null means "inherit". A configured false/zero/empty list is retained
        // as an explicit override and is never replaced by a lower-priority value.
        private static void Merge(KnowledgeV2RecordPolicy target, KnowledgeV2RecordPolicy source)
        {
            if (source.RequireManualReview.HasValue) target.RequireManualReview = source.RequireManualReview;
            if (source.AllowAutoDirectReply.HasValue) target.AllowAutoDirectReply = source.AllowAutoDirectReply;
            if (source.AllowSemanticMatch.HasValue) target.AllowSemanticMatch = source.AllowSemanticMatch;
            if (source.AllowContextInheritance.HasValue) target.AllowContextInheritance = source.AllowContextInheritance;
            if (source.RequireProductMatch.HasValue) target.RequireProductMatch = source.RequireProductMatch;
            if (source.RequireOrderMatch.HasValue) target.RequireOrderMatch = source.RequireOrderMatch;
            if (source.RequireConditions.HasValue) target.RequireConditions = source.RequireConditions;
            if (source.RequireImageEvidence.HasValue) target.RequireImageEvidence = source.RequireImageEvidence;
            if (source.MinSemanticScore.HasValue) target.MinSemanticScore = source.MinSemanticScore;
            if (source.MinConfidence.HasValue) target.MinConfidence = source.MinConfidence;
            if (source.RequiredImageKnowledgeIds != null)
                target.RequiredImageKnowledgeIds = new List<string>(source.RequiredImageKnowledgeIds);
        }
    }
}
