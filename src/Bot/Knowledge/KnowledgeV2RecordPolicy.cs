using Newtonsoft.Json;
using System;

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
        public double? MinSemanticScore { get; set; }
        public double? MinConfidence { get; set; }

        public static KnowledgeV2RecordPolicy GeneralDefault()
        {
            return new KnowledgeV2RecordPolicy
            {
                Version = 1,
                Scope = "general",
                StrategyScope = "shop_default",
                AllowSemanticMatch = true,
                AllowContextInheritance = true
            };
        }
    }

    internal static class KnowledgeV2PolicyJson
    {
        public static string Serialize(KnowledgeV2RecordPolicy policy)
        {
            return JsonConvert.SerializeObject(policy ?? KnowledgeV2RecordPolicy.GeneralDefault(), Formatting.None);
        }

        public static KnowledgeV2RecordPolicy Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return KnowledgeV2RecordPolicy.GeneralDefault();
            try
            {
                var policy = JsonConvert.DeserializeObject<KnowledgeV2RecordPolicy>(json);
                if (policy == null) return KnowledgeV2RecordPolicy.GeneralDefault();
                if (policy.Version <= 0) policy.Version = 1;
                if (string.IsNullOrWhiteSpace(policy.Scope)) policy.Scope = "general";
                if (string.IsNullOrWhiteSpace(policy.StrategyScope)) policy.StrategyScope = "shop_default";
                if (!policy.AllowSemanticMatch.HasValue) policy.AllowSemanticMatch = true;
                if (!policy.AllowContextInheritance.HasValue) policy.AllowContextInheritance = true;
                return policy;
            }
            catch (Exception)
            {
                return KnowledgeV2RecordPolicy.GeneralDefault();
            }
        }
    }
}
