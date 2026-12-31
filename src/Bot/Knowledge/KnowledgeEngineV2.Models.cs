using Bot.ChromeNs;
using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Bot.Knowledge
{
    internal static class KnowledgeEngineV2Constants
    {
        public const int SchemaVersion = 2;
        public const int DatabaseSchemaVersion = 4;
        public const string ModeProduction = "production";
        public const string ModeShadow = "shadow";
        public const string SettingsEnabled = "knowledge.engine_v2.enabled";
        public const string SettingsMode = "knowledge.engine_v2.mode";
        public const string SettingsDirectThreshold = "knowledge.engine_v2.direct_threshold";
        public const string SettingsMinConfidence = "knowledge.engine_v2.min_confidence";
        public const string SettingsMigrationVersion = "knowledge.engine_v2.migration_version";
        public const double DefaultDirectThreshold = 0.82;
        public const double DefaultMinConfidence = 0.68;
    }

    internal sealed class KnowledgeV2RecordRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        public string Type { get; set; }
        public string Title { get; set; }
        public string Intent { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public string EntitiesJson { get; set; }
        public string AliasesJson { get; set; }
        public string Answer { get; set; }
        public string ShortAnswer { get; set; }
        public string ConditionsJson { get; set; }
        public string ExclusionsJson { get; set; }
        public string RequiredContextJson { get; set; }
        public string ProductIdsJson { get; set; }
        public string EvidenceImageKnowledgeIdsJson { get; set; }
        public string EvidenceImageMessageRefsJson { get; set; }
        public string EvidenceOrderRefsJson { get; set; }
        public string PolicyJson { get; set; }
        public string RiskLevel { get; set; }
        public string SourceType { get; set; }
        public string SourceId { get; set; }
        public double Authority { get; set; }
        public double Confidence { get; set; }
        public int UseCount { get; set; }
        public int AcceptedCount { get; set; }
        public int CorrectionCount { get; set; }
        public int WithdrawCount { get; set; }
        public bool Enabled { get; set; }
        public string Status { get; set; }
        public long CreatedAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
        public long LastVerifiedAtTicks { get; set; }
    }

    // Immutable operator corrections are kept in the shop-scoped V2 database,
    // not in a fuzzy Q/A cache. The full previous snapshot permits safe rollback.
    internal sealed class KnowledgeV2ManualEditRevisionRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        [Indexed]
        public string KnowledgeId { get; set; }
        public string MessageRecordId { get; set; }
        public string Action { get; set; }
        public string PreviousJson { get; set; }
        public string CurrentJson { get; set; }
        public long CreatedAtTicks { get; set; }
    }

    // Immutable derived fact versions. A row is current only when its parent
    // version matches the committed Knowledge V2 record; never an authority on its own.
    internal sealed class KnowledgeV2AtomicFactRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        [Indexed]
        public string KnowledgeId { get; set; }
        [Indexed]
        public string ParentVersion { get; set; }
        public string FactKey { get; set; }
        public string FactValue { get; set; }
        public string EvidenceClause { get; set; }
        public string SourceId { get; set; }
        public string RevisionId { get; set; }
        public string EvidenceReference { get; set; }
    }

    internal sealed class KnowledgeV2MetaRow
    {
        [PrimaryKey]
        public string Key { get; set; }
        public string Value { get; set; }
    }

    // Shop-scoped policy rules are stored independently from knowledge records.
    // Revision and hash form a CAS-protected durable configuration snapshot.
    internal sealed class KnowledgeV2StrategyRuleRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        [Indexed]
        public string ShopId { get; set; }
        public string Scope { get; set; }
        public string TargetId { get; set; }
        public long Revision { get; set; }
        public string PolicyJson { get; set; }
        public string PolicyHash { get; set; }
        public bool Enabled { get; set; }
        public string UpdatedBy { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    // Immutable append-only snapshots for shop strategy changes. The composite
    // identity (RuleId, Revision) makes every accepted CAS update auditable.
    internal sealed class KnowledgeV2StrategyRuleHistoryRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        [Indexed]
        public string ShopId { get; set; }
        [Indexed]
        public string RuleId { get; set; }
        public string Scope { get; set; }
        public string TargetId { get; set; }
        public long Revision { get; set; }
        public string PolicyJson { get; set; }
        public string PolicyHash { get; set; }
        public bool Enabled { get; set; }
        public string UpdatedBy { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    public sealed class KnowledgeV2Record
    {
        private double _confidence;

        public string Id { get; set; }
        public string Type { get; set; }
        public string Title { get; set; }
        public string Intent { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public List<string> Entities { get; set; }
        public List<string> Aliases { get; set; }
        public string Answer { get; set; }
        public string ShortAnswer { get; set; }
        public List<string> Conditions { get; set; }
        public List<string> Exclusions { get; set; }
        public List<string> RequiredContext { get; set; }
        public List<string> ProductIds { get; set; }
        // Verified provenance links. These are identifiers/references, not facts
        // inferred from OCR or buyer-provided text.
        public List<string> EvidenceImageKnowledgeIds { get; set; }
        public List<string> EvidenceImageMessageRefs { get; set; }
        public List<string> EvidenceOrderRefs { get; set; }
        // Optional operator policy. Null/empty means general knowledge with no extra business scope gates.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public KnowledgeV2RecordPolicy Policy { get; set; }
        public string RiskLevel { get; set; }
        public string SourceType { get; set; }
        public string SourceId { get; set; }
        // Import-only evidence tokens are mapped to exact local source message IDs
        // before promotion; never persist model-supplied tokens as knowledge facts.
        [JsonIgnore]
        public List<string> ImportEvidenceTokens { get; set; }
        public double Authority { get; set; }
        public double Confidence
        {
            get { return KnowledgeV2ConfidencePolicy.Resolve(this, _confidence); }
            set { _confidence = value; }
        }
        public int UseCount { get; set; }
        public int AcceptedCount { get; set; }
        public int CorrectionCount { get; set; }
        public int WithdrawCount { get; set; }
        public bool Enabled { get; set; }
        public string Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime LastVerifiedAt { get; set; }

        public KnowledgeV2Record()
        {
            Entities = new List<string>();
            Aliases = new List<string>();
            Conditions = new List<string>();
            Exclusions = new List<string>();
            RequiredContext = new List<string>();
            ProductIds = new List<string>();
            EvidenceImageKnowledgeIds = new List<string>();
            EvidenceImageMessageRefs = new List<string>();
            EvidenceOrderRefs = new List<string>();
            ImportEvidenceTokens = new List<string>();
        }

        public string ConfidenceText
        {
            get { return (Confidence * 100).ToString("0") + "%"; }
        }

        public string UpdatedAtText
        {
            get { return UpdatedAt == DateTime.MinValue ? "-" : UpdatedAt.ToString("yyyy-MM-dd HH:mm"); }
        }
    }

    internal static class KnowledgeV2ConfidencePolicy
    {
        // Historical V2 migration assigned every profile-less record exactly
        // 0.80 * 0.55 + 0.75 * 0.45 = 0.7775. Treat only that exact legacy
        // sentinel (and missing confidence) as uncalibrated; preserve deliberate
        // operator/feedback confidence values unchanged.
        private const double LegacyUniformSentinel = 0.7775;

        public static double Resolve(KnowledgeV2Record record, double stored)
        {
            // Zero is a deliberate deny value; absent/invalid input is also
            // untrusted. Estimation is only an explicit authoring operation.
            return Clamp(stored);
        }

        public static double Estimate(KnowledgeV2Record record)
        {
            if (record == null) return 0.72;
            var source = (record.SourceType ?? string.Empty).Trim().ToLowerInvariant();
            double value;
            if (source.Contains("人工") || source.Contains("manual")) value = 0.92;
            else if (source.Contains("fixed") || source.Contains("固定")) value = 0.90;
            else if (source.Contains("导入") || source.Contains("import")) value = 0.84;
            else if (source.Contains("学习") || source.Contains("candidate")) value = 0.74;
            else if (source.Contains("legacy") || source.Length == 0) value = 0.76;
            else value = 0.80;

            var title = (record.Title ?? string.Empty).Trim();
            var answer = (record.Answer ?? string.Empty).Trim();
            if (title.Length >= 4 && title.Length <= 80) value += 0.012;
            if (answer.Length >= 20 && answer.Length <= 600) value += 0.018;
            else if (answer.Length > 600) value += 0.008;
            if (!string.Equals(record.Intent, "general", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(record.Intent)) value += 0.022;
            if (!string.Equals(record.Predicate, "general", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(record.Predicate)) value += 0.032;
            if (!string.IsNullOrWhiteSpace(record.Subject)) value += 0.012;
            if (record.Entities != null && record.Entities.Count > 0) value += 0.018;
            if (record.Aliases != null && record.Aliases.Count >= 2) value += 0.012;
            if (record.ProductIds != null && record.ProductIds.Count > 0) value += 0.025;
            if (record.Conditions != null && record.Conditions.Count > 0) value += 0.008;
            if (record.RequiredContext != null && record.RequiredContext.Count > 0) value += 0.008;

            value += Math.Min(0.05, Math.Max(0, record.AcceptedCount) * 0.008);
            value -= Math.Min(0.12, Math.Max(0, record.CorrectionCount) * 0.025);
            value -= Math.Min(0.08, Math.Max(0, record.WithdrawCount) * 0.020);
            return Math.Max(0.55, Math.Min(0.97, value));
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            return Math.Max(0, Math.Min(1, value));
        }
    }

    internal sealed class KnowledgeV2DependencyProofStep
    {
        public string From { get; set; }
        public string To { get; set; }
        public string ProductId { get; set; }
        public string Evidence { get; set; }
        public DateTime ObservedAt { get; set; }
    }

    internal sealed class KnowledgeV2DependencyProof
    {
        public string Condition { get; set; }
        public List<KnowledgeV2DependencyProofStep> Steps { get; set; }
    }

    internal sealed class KnowledgeV2Query
    {
        public string Original { get; set; }
        // Original buyer wording is retained separately when V2 retrieval uses a
        // context-resolved query; it is for trace/prompt display, not scoring.
        public string UserOriginal { get; set; }
        // Populated only from the verified order ledger, never buyer/OCR text.
        internal string VerifiedCommerceScope { get; set; }
        // Current-turn evidence only. Never copied into working memory or built from OCR text.
        internal bool PolicyOrderVerified { get; set; }
        internal string PolicyOrderItemId { get; set; }
        internal CommerceContextSnapshot PolicyCommerce { get; set; }
        internal string PolicyEvidenceBuyer { get; set; }
        internal string PolicyVerifiedImageId { get; set; }
        internal string PolicyImageMessageKey { get; set; }
        internal Action<IEnumerable<int>> PolicyEvidenceLoader { get; set; }
        internal Action<string> PolicyScoreRejectionObserver { get; set; }
        // One immutable, ShopId-scoped strategy snapshot per decision; never reload per candidate.
        internal List<KnowledgeV2StrategyRule> StrategyRules { get; set; }
        internal string StrategyShopId { get; set; }
        internal string StrategyRulesLoadError { get; set; }
        // True when a product-scoped turn could not be mapped to one verified
        // category per product from this exact shop's seller catalog.
        internal bool ProductCategoryResolutionIncomplete { get; set; }
        internal bool ProductEvidenceConflict { get; set; }
        // Distinguishes truncated (>10) product scope from a resolvable
        // multi-product ambiguity. An ordinal reference may clear the latter.
        internal bool ProductReferenceOverflow { get; set; }
        internal bool ObjectEvidenceConflict { get; set; }
        internal bool ObjectReferenceOverflow { get; set; }
        internal bool RecallBudgetAmbiguous { get; set; }
        internal bool IsOrdinalProductReference { get; set; }
        internal bool IsOrdinalObjectReference { get; set; }
        internal string ResolvedObjectReference { get; set; }
        internal List<string> ObjectReferences { get; set; }
        // Current buyer text plus explicitly reported, still-live buyer facts
        // from this same ShopKey/buyer conversation. Never verified commerce state.
        // Current-turn buyer wording is separate from accepted, non-conflicted evidence.
        internal string CurrentConditionEvidence { get; set; }
        internal string ConditionEvidence { get; set; }
        internal List<KnowledgeV2ConversationFact> ContextFacts { get; set; }
        internal DateTime ObservedAt { get; set; }
        // Set only by the bounded explicit multi-product question splitter.
        internal string IndependentProductId { get; set; }
        internal string IndependentQuestion { get; set; }
        public string Normalized { get; set; }
        public string Intent { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public List<string> Entities { get; set; }
        public bool ContextDependent { get; set; }
        public string WorkingMemoryReason { get; set; }

        public KnowledgeV2Query()
        {
            Entities = new List<string>();
            ObjectReferences = new List<string>();
            ContextFacts = new List<KnowledgeV2ConversationFact>();
        }
    }

    internal sealed class KnowledgeV2Match
    {
        public KnowledgeV2Record Record { get; set; }
        internal KnowledgeV2Query ContextQuery { get; set; }
        public string SemanticIntent { get; set; }
        public string SemanticPredicate { get; set; }
        public List<string> SemanticEntities { get; set; }
        public double Score { get; set; }
        public double AliasScore { get; set; }
        public double EntityScore { get; set; }
        public double PredicateScore { get; set; }
        public double IntentScore { get; set; }
        public double ConfidenceScore { get; set; }
        public string Reason { get; set; }
    }

    internal sealed class KnowledgeV2Decision
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; }
        public bool CanDirectReply { get; set; }
        public bool HasConflict { get; set; }
        public bool RecallBudgetAmbiguous { get; set; }
        public string Reason { get; set; }
        // Structured diagnostics keep conversational context, handoff policy and
        // the V2 local safety gate independently observable.
        public bool? HandoffRuleHit { get; set; }
        public string HandoffRuleReason { get; set; }
        public bool ContextDependent { get; set; }
        public string WorkingMemoryReason { get; set; }
        public string SafetyGateReason { get; set; }
        public string DirectReplyDecision { get; set; }
        public string Answer { get; set; }
        public KnowledgeV2Query Query { get; set; }
        internal string SnapshotGeneration { get; set; }
        public List<KnowledgeV2Match> Matches { get; set; }
        // Broader production-approved semantic candidates may ground AI synthesis,
        // but they never authorize a local direct send.
        internal List<KnowledgeV2Match> ContextMatches { get; set; }
        // The selected match can differ from the score-ranked display list.
        public KnowledgeV2Match SelectedMatch { get; set; }
        public int CandidateCount { get; set; }
        public int RawCandidateCount { get; set; }
        public int RankedCandidateCount { get; set; }
        public int ProductionCandidateCount { get; set; }
        public int PolicyScopeRejectedCount { get; set; }
        public int PolicyScoreRejectedCount { get; set; }
        public string PolicyRejectionSummary { get; set; }
        public string EffectiveRecordPolicy { get; set; }
        public string RiskGateSource { get; set; }
        public long ParseMs { get; set; }
        public long RecallMs { get; set; }
        public long RankMs { get; set; }
        public long DecisionMs { get; set; }
        public long TotalMs { get; set; }
        public string ConditionalAdviceKey { get; set; }
        public string ConditionalAdviceOrderId { get; set; }
        public string ConditionalAdviceItemId { get; set; }
        public string ConditionalAdviceItemTitle { get; set; }
        public string ConditionalAdviceSkuText { get; set; }
        public string ConditionalAdviceImageMessageKey { get; set; }
        public string ConditionalAdviceImageKnowledgeId { get; set; }

        public KnowledgeV2Decision()
        {
            Matches = new List<KnowledgeV2Match>();
            ContextMatches = new List<KnowledgeV2Match>();
            RawCandidateCount = RankedCandidateCount = ProductionCandidateCount = -1;
            Reason = string.Empty;
            Answer = string.Empty;
        }
    }

    internal sealed class KnowledgeV2Conflict
    {
        public string FactKey { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public bool RequiresScopeReview { get; set; }
        public bool ReviewIncomplete { get; set; }
        public string AtomicIndexKey { get; set; }
        public string ResolutionMode { get { return ReviewIncomplete ? "检测预算已达上限，需分范围继续审查" : RequiresScopeReview ? "需调整适用范围" : "同范围冲突"; } }
        public List<KnowledgeV2Record> Records { get; set; }

        public KnowledgeV2Conflict()
        {
            Records = new List<KnowledgeV2Record>();
        }
    }

    internal sealed class KnowledgeV2AtomicConflictItem
    {
        public string KnowledgeId { get; set; }
        public string Title { get; set; }
        public string AtomId { get; set; }
        public string FactValue { get; set; }
        public string EvidenceClause { get; set; }
        public string EvidenceReference { get; set; }
        public string ParentVersion { get; set; }
    }

    internal sealed class KnowledgeV2AtomicConflictPreview
    {
        public string ConflictKey { get; set; }
        public string Fingerprint { get; set; }
        public bool CanBatch { get; set; }
        public string Reason { get; set; }
        public List<KnowledgeV2AtomicConflictItem> Items { get; set; } = new List<KnowledgeV2AtomicConflictItem>();
    }

    internal sealed class KnowledgeV2Stats
    {
        public int Total { get; set; }
        public int BusinessFacts { get; set; }
        public int Procedures { get; set; }
        public int SafetyRules { get; set; }
        public int LearningCandidates { get; set; }
        public int ProductBound { get; set; }
        public int Conflicts { get; set; }
        public DateTime SnapshotBuiltAt { get; set; }
        public string DatabasePath { get; set; }
    }

    internal sealed class KnowledgeV2Settings
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; }
        public double DirectThreshold { get; set; }
        public double MinConfidence { get; set; }
    }

    internal sealed class KnowledgeV2ConversationFact
    {
        public string ProductId { get; set; }
        public string ObjectId { get; set; }
        // All attributes of a composite object must match, not only the indexed attribute.
        public string CompositeObjectScope { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public bool? Value { get; set; }
        public decimal? NumericValue { get; set; }
        public string Unit { get; set; }
        // Canonical text value for categorical facts such as buyer region/platform.
        public string TextValue { get; set; }
        public string Evidence { get; set; }
        public DateTime ObservedAt { get; set; }
        public bool IsConflicted { get; set; }
    }

    internal sealed class KnowledgeV2WorkingMemory
    {
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string Subject { get; set; }
        public string Predicate { get; set; }
        public string Intent { get; set; }
        public List<string> Entities { get; set; }
        public DateTime UpdatedAt { get; set; }
        // Source-message event time, separate from cache touch time. Prevents
        // delayed/out-of-order messages from overwriting a newer buyer fact.
        public DateTime LastObservedAt { get; set; }
        internal bool ProductEvidenceConflict { get; set; }
        internal bool ProductReferenceOverflow { get; set; }
        internal bool ObjectEvidenceConflict { get; set; }
        internal bool ObjectReferenceOverflow { get; set; }
        public List<string> ObjectReferences { get; set; }
        public List<KnowledgeV2ConversationFact> FactStates { get; set; }

        public KnowledgeV2WorkingMemory()
        {
            Entities = new List<string>();
            ObjectReferences = new List<string>();
            FactStates = new List<KnowledgeV2ConversationFact>();
        }
    }
}
