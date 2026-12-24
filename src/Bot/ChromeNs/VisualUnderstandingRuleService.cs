using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace Bot.ChromeNs
{
    internal sealed class VisualUnderstandingRuleEntity
    {
        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Name { get; set; }
        public string AppName { get; set; }
        public string ScreenName { get; set; }
        public string RequiredKeywords { get; set; }
        public string OptionalKeywords { get; set; }
        public string ExcludedKeywords { get; set; }
        public string FieldPatterns { get; set; }
        public string Description { get; set; }
        public bool Enabled { get; set; }
        public long CreatedAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class VisualUnderstandingMatch
    {
        public string RuleId { get; set; }
        public string RuleFingerprint { get; set; }
        public string RuleName { get; set; }
        public string AppName { get; set; }
        public string ScreenName { get; set; }
        public string Description { get; set; }
        public double Score { get; set; }
        public Dictionary<string, string> ExtractedFields { get; set; }
        public string ContextText { get; set; }
    }

    internal static class VisualUnderstandingRuleService
    {
        private static readonly object Sync = new object();
        private static bool _ready;

        public static List<VisualUnderstandingRuleEntity> Load(string shopId, string seller)
        {
            EnsureScope(shopId, seller);
            EnsureSchema();
            EnsureDefaultMobileAccountTemplate(shopId, seller);
            lock (Sync)
                return (DbHelper.Db.Select(typeof(VisualUnderstandingRuleEntity),
                    "where ShopKey = ? and Seller = ? order by UpdatedAtTicks desc", shopId, seller)
                    ?? new List<object>()).OfType<VisualUnderstandingRuleEntity>().ToList();
        }

        public static void Save(string shopId, string seller, VisualUnderstandingRuleEntity rule)
        {
            EnsureScope(shopId, seller);
            if (rule == null) throw new ArgumentNullException("rule");
            rule.EntityId = string.IsNullOrWhiteSpace(rule.EntityId) ? Guid.NewGuid().ToString("N") : rule.EntityId.Trim();
            rule.ShopKey = shopId;
            rule.Seller = seller;
            rule.Name = Clean(rule.Name, 120);
            rule.AppName = Clean(rule.AppName, 120);
            rule.ScreenName = Clean(rule.ScreenName, 120);
            rule.RequiredKeywords = Clean(rule.RequiredKeywords, 2000);
            rule.OptionalKeywords = Clean(rule.OptionalKeywords, 2000);
            rule.ExcludedKeywords = Clean(rule.ExcludedKeywords, 1000);
            rule.FieldPatterns = Clean(rule.FieldPatterns, 6000);
            rule.Description = Clean(rule.Description, 1200);
            if (rule.Name.Length == 0 || rule.RequiredKeywords.Length == 0)
                throw new InvalidOperationException("规则名称和必需 OCR 关键词不能为空。");
            if (rule.Enabled && !SplitApplicationNames(rule.AppName).Any())
                throw new InvalidOperationException("启用视觉理解规则前必须填写至少一个真实应用名称，不能使用占位符或空值。");
            ValidatePatterns(rule.FieldPatterns);
            EnsureSchema();
            lock (Sync)
            {
                var old = (DbHelper.Db.Select(typeof(VisualUnderstandingRuleEntity),
                    "where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    rule.EntityId, shopId, seller) ?? new List<object>())
                    .OfType<VisualUnderstandingRuleEntity>().FirstOrDefault();
                var now = DateTime.Now.Ticks;
                if (old == null) rule.CreatedAtTicks = now;
                else rule.CreatedAtTicks = old.CreatedAtTicks;
                rule.UpdatedAtTicks = now;
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { rule });
            }
        }

        public static bool Delete(string shopId, string seller, string id)
        {
            EnsureScope(shopId, seller);
            EnsureSchema();
            lock (Sync)
            {
                var rows = (DbHelper.Db.Select(typeof(VisualUnderstandingRuleEntity),
                    "where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    (id ?? string.Empty).Trim(), shopId, seller) ?? new List<object>())
                    .OfType<VisualUnderstandingRuleEntity>().ToList();
                if (rows.Count == 0) return false;
                // Keep the generic template as a disabled row so it is not silently
                // recreated after the operator intentionally removes it.
                rows[0].Enabled = false;
                rows[0].UpdatedAtTicks = DateTime.Now.Ticks;
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { rows[0] });
                return true;
            }
        }

        public static bool TryMatch(string shopId, string seller, string ocrText, out VisualUnderstandingMatch match)
        {
            match = null;
            EnsureScope(shopId, seller);
            ocrText = (ocrText ?? string.Empty).Trim();
            if (ocrText.Length < 4) return false;
            var rules = Load(shopId, seller).Where(x => x.Enabled).ToList();
            var normalizedOcrText = NormalizeApplicationText(ocrText);
            VisualUnderstandingRuleEntity best = null;
            double bestScore = 0;
            var tied = false;
            foreach (var rule in rules)
            {
                if (IsApplicationNamePlaceholder(rule.AppName)) continue;
                var configuredNames = SplitApplicationNames(rule.AppName).ToList();
                // An enabled visual rule without a concrete application identity is ambiguous.
                // Fail closed even if a legacy row bypassed the current Save validation.
                if (configuredNames.Count == 0 || !configuredNames.Any(name =>
                    normalizedOcrText.IndexOf(NormalizeApplicationText(name), StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                var required = Split(rule.RequiredKeywords);
                if (required.Count == 0 || required.Any(x => ocrText.IndexOf(x, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;
                var excluded = Split(rule.ExcludedKeywords);
                if (excluded.Any(x => ocrText.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;
                var optional = Split(rule.OptionalKeywords);
                var score = required.Count + optional.Count(x => ocrText.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0) * 0.5;
                if (score > bestScore) { best = rule; bestScore = score; tied = false; }
                else if (score == bestScore && best != null && best.EntityId != rule.EntityId) tied = true;
            }
            if (best == null || tied) return false; // competing rule interpretations are not authoritative

            var fields = Extract(best.FieldPatterns, ocrText);
            var context = BuildContext(best, fields);
            match = new VisualUnderstandingMatch
            {
                RuleId = best.EntityId,
                RuleFingerprint = RuleFingerprint(best),
                RuleName = best.Name,
                AppName = best.AppName,
                ScreenName = best.ScreenName,
                Description = best.Description,
                Score = bestScore,
                ExtractedFields = fields,
                ContextText = context
            };
            Log.Info("OCR 命中视觉理解预设: shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopId)
                + ", ruleId=" + best.EntityId + ", fields=" + fields.Count);
            return true;
        }

        internal static string RuleFingerprint(VisualUnderstandingRuleEntity rule)
        {
            if (rule == null) return string.Empty;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(JObject.FromObject(rule)
                    .ToString(Newtonsoft.Json.Formatting.None)))).Replace("-", "").ToLowerInvariant();
        }

        internal static bool IsMatchCurrent(string shopId, string seller, string ocrText, string id, string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fingerprint)) return false;
            VisualUnderstandingMatch current;
            return TryMatch(shopId, seller, ocrText, out current)
                && string.Equals(current.RuleId, id, StringComparison.Ordinal)
                && string.Equals(current.RuleFingerprint, fingerprint, StringComparison.Ordinal);
        }

        public static bool TryResolveConfiguredApplication(
            string shopId,
            string seller,
            string visualText,
            out string applicationName,
            out VisualUnderstandingRuleEntity matchedRule)
        {
            applicationName = string.Empty;
            matchedRule = null;
            EnsureScope(shopId, seller);
            var normalizedText = NormalizeApplicationText(visualText);
            if (normalizedText.Length == 0) return false;

            foreach (var rule in Load(shopId, seller).Where(x => x != null && x.Enabled))
            {
                foreach (var name in SplitApplicationNames(rule.AppName))
                {
                    var normalizedName = NormalizeApplicationText(name);
                    if (normalizedName.Length < 2
                        || normalizedText.IndexOf(normalizedName, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    applicationName = name;
                    matchedRule = rule;
                    return true;
                }
            }
            return false;
        }

        private static IEnumerable<string> SplitApplicationNames(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { '\r', '\n', ',', '，', ';', '；', '|' },
                    StringSplitOptions.RemoveEmptyEntries)
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length >= 2 && !IsApplicationNamePlaceholder(x))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsApplicationNamePlaceholder(string value)
        {
            var name = (value ?? string.Empty).Trim();
            return name.Contains("{") || name.Contains("}");
        }

        private static string NormalizeApplicationText(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim(), @"\s+", string.Empty)
                .ToLowerInvariant();
        }

        private static Dictionary<string, string> Extract(string patterns, string text)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (patterns ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var split = line.IndexOf('|');
                if (split <= 0 || split >= line.Length - 1) continue;
                var name = line.Substring(0, split).Trim();
                var pattern = line.Substring(split + 1).Trim();
                try
                {
                    var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromMilliseconds(80));
                    if (!m.Success) continue;
                    var value = m.Groups.Count > 1 ? m.Groups[1].Value.Trim() : m.Value.Trim();
                    if (value.Length > 0) result[name] = value.Length > 240 ? value.Substring(0, 240) : value;
                }
                catch (RegexMatchTimeoutException) { }
            }
            return result;
        }

        private static string BuildContext(VisualUnderstandingRuleEntity rule, Dictionary<string, string> fields)
        {
            var appName = string.Equals(rule.AppName, "{应用名称}", StringComparison.Ordinal)
                ? "应用名称未限定，由图片内容识别"
                : (rule.AppName ?? string.Empty).Trim();
            var screenName = string.Equals(rule.ScreenName, "{页面名称}", StringComparison.Ordinal)
                ? "页面名称未限定，由图片内容识别"
                : (rule.ScreenName ?? string.Empty).Trim();
            var lines = new List<string>
            {
                "【视觉理解命中】" + appName + " / " + screenName,
                "页面判定：" + rule.Description
            };
            foreach (var field in fields) lines.Add(field.Key + "：" + field.Value);
            lines.Add("以上为本张图片 OCR 直接提取的事实；回答时结合当前买家问题和同一店铺知识库，不得把图片事实误当成买家提问。");
            return string.Join("\n", lines.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private static void ValidatePatterns(string patterns)
        {
            foreach (var line in (patterns ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var split = line.IndexOf('|');
                if (split <= 0 || split >= line.Length - 1) throw new InvalidOperationException("字段提取规则格式应为：字段名|正则表达式");
                try { new Regex(line.Substring(split + 1).Trim(), RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromMilliseconds(80)); }
                catch (ArgumentException ex) { throw new InvalidOperationException("字段提取正则表达式无效：" + ex.Message); }
            }
        }

        private static List<string> Split(string value)
        {
            return (value ?? string.Empty).Split(new[] { '\r', '\n', '|', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void EnsureScope(string shopId, string seller)
        {
            shopId = (shopId ?? string.Empty).Trim();
            seller = (seller ?? string.Empty).Trim();
            if (shopId.Length == 0 || seller.Length == 0) throw new InvalidOperationException("缺少店铺身份，拒绝访问视觉理解规则。");
            var shop = ShopContextLocator.ResolveRuntimeByShopId(shopId);
            if (shop == null
                || !string.Equals(shop.ShopId, shopId, StringComparison.Ordinal)
                || !string.Equals(shop.SellerNick, seller, StringComparison.Ordinal))
                throw new InvalidOperationException("视觉理解规则的 ShopId 与店铺身份不匹配。");
        }

        private static void EnsureDefaultMobileAccountTemplate(string shopId, string seller)
        {
            lock (Sync)
            {
                var rules = (DbHelper.Db.Select(typeof(VisualUnderstandingRuleEntity),
                    "where ShopKey = ? and Seller = ?", shopId, seller) ?? new List<object>())
                    .OfType<VisualUnderstandingRuleEntity>().ToList();

                // One-time conversion is limited to the byte-for-byte legacy seed values.
                // If an operator edited any field, preserve that rule and all of its settings.
                var legacy = rules.FirstOrDefault(IsLegacySeededMobileAccountRule);
                if (legacy != null)
                {
                    ApplyGenericAccountTemplate(legacy);
                    legacy.Enabled = false;
                    legacy.UpdatedAtTicks = DateTime.Now.Ticks;
                    DbHelper.Db.SaveRecordsInTransaction(new List<object> { legacy });
                    rules = (DbHelper.Db.Select(typeof(VisualUnderstandingRuleEntity),
                        "where ShopKey = ? and Seller = ?", shopId, seller) ?? new List<object>())
                        .OfType<VisualUnderstandingRuleEntity>().ToList();
                }

                if (rules.Any(x => string.Equals(x.Name, "移动端账号中心（通用模板）", StringComparison.Ordinal)))
                    return;

                var now = DateTime.Now.Ticks;
                var template = new VisualUnderstandingRuleEntity
                {
                    EntityId = Guid.NewGuid().ToString("N"),
                    ShopKey = shopId,
                    Seller = seller,
                    CreatedAtTicks = now,
                    UpdatedAtTicks = now
                };
                ApplyGenericAccountTemplate(template);
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { template });
            }
        }

        private static bool IsLegacySeededMobileAccountRule(VisualUnderstandingRuleEntity rule)
        {
            if (rule == null) return false;
            return string.Equals(rule.Name, "手机端酷狗账号中心", StringComparison.Ordinal)
                && string.Equals(rule.AppName, "酷狗音乐", StringComparison.Ordinal)
                && string.Equals(rule.ScreenName, "账号中心", StringComparison.Ordinal)
                && string.Equals(rule.RequiredKeywords,
                    string.Join(Environment.NewLine, new[] { "帐号中心", "酷狗ID", "编辑资料", "帐号与绑定", "我的会员" }),
                    StringComparison.Ordinal)
                && string.Equals(rule.OptionalKeywords,
                    string.Join(Environment.NewLine, new[] { "主页隐私设置", "我的酷币", "已购音乐", "超级VIP" }),
                    StringComparison.Ordinal)
                && string.Equals(rule.ExcludedKeywords,
                    string.Join(Environment.NewLine, new[] { "登录页", "验证码" }),
                    StringComparison.Ordinal)
                && string.Equals(rule.FieldPatterns,
                    @"酷狗ID|酷狗ID\s*[:：]?\s*([A-Za-z0-9_-]{5,})" + Environment.NewLine
                        + @"昵称|帐号中心\s*[\r\n]+([^\r\n]+)\s*[\r\n]+酷狗ID" + Environment.NewLine
                        + @"会员状态|我的会员\s*[\r\n]+(超级VIP)" + Environment.NewLine
                        + @"会员到期|超级VIP\s*(\d{4}-\d{2}-\d{2}到期)",
                    StringComparison.Ordinal)
                && string.Equals(rule.Description,
                    "识别手机端酷狗音乐账号中心页面；提取酷狗ID、昵称、会员等级和到期日期。账号ID、昵称等字段按 OCR 原文保留，不做通用长数字脱敏。",
                    StringComparison.Ordinal);
        }

        private static void ApplyGenericAccountTemplate(VisualUnderstandingRuleEntity rule)
        {
            rule.Name = "移动端账号中心（通用模板）";
            rule.AppName = "{应用名称}";
            rule.ScreenName = "账号中心";
            rule.RequiredKeywords = string.Join(Environment.NewLine, new[] { "编辑资料", "我的会员" });
            rule.OptionalKeywords = string.Join(Environment.NewLine, new[]
            {
                "账号中心", "帐号中心", "账号与绑定", "帐号与绑定",
                "主页隐私设置", "余额", "已购内容", "已购音乐", "VIP"
            });
            rule.ExcludedKeywords = string.Join(Environment.NewLine, new[] { "登录页", "验证码" });
            rule.FieldPatterns = @"账号ID|(?:^|[\r\n])[^\r\n]{0,16}ID\s*[:：]?\s*([A-Za-z0-9_-]{5,})" + Environment.NewLine
                + @"昵称|(?:账号|帐号)中心\s*[\r\n]+([^\r\n]+)" + Environment.NewLine
                + @"会员状态|我的会员\s*[\r\n]+([^\r\n]+)" + Environment.NewLine
                + @"会员到期|(?:VIP|会员)[^\r\n]*?(\d{4}-\d{2}-\d{2}到期)";
            rule.Description = "识别移动端账号中心页面；提取账号ID、昵称、会员等级和到期日期。请填写当前店铺的真实应用名称并核对关键词后再启用。";
            rule.Enabled = false;
        }

        private static void EnsureSchema()
        {
            if (_ready) return;
            lock (Sync)
            {
                if (_ready) return;
                DbHelper.Db.Execute("create table if not exists VisualUnderstandingRuleEntity (EntityId text primary key not null,ShopKey text not null,Seller text not null,Name text,AppName text,ScreenName text,RequiredKeywords text,OptionalKeywords text,ExcludedKeywords text,FieldPatterns text,Description text,Enabled integer not null default 1,CreatedAtTicks integer not null default 0,UpdatedAtTicks integer not null default 0)");
                DbHelper.Db.Execute("create index if not exists IX_VisualUnderstandingRule_ShopSeller on VisualUnderstandingRuleEntity(ShopKey,Seller,Enabled,UpdatedAtTicks)");
                _ready = true;
            }
        }

        private static string Clean(string value, int max)
        {
            value = (value ?? string.Empty).Trim();
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}