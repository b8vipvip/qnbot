using Bot.Knowledge;
using BotLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Bot.ChromeNs
{
    internal enum AnswerValidationAction
    {
        Pass,
        Regenerate,
        SafeFallback
    }

    internal sealed class AnswerValidationResult
    {
        public AnswerValidationAction Action { get; set; }
        public List<string> Issues { get; set; }
        public string Reason { get; set; }
        public string RegenerationInstruction { get; set; }

        public AnswerValidationResult()
        {
            Action = AnswerValidationAction.Pass;
            Issues = new List<string>();
            Reason = "通过";
            RegenerationInstruction = string.Empty;
        }
    }

    internal static class PreSendAnswerValidator
    {
        private static readonly string[] MachinePhrases =
        {
            "作为ai", "作为一个ai", "作为人工智能", "我是ai", "我是一个ai", "根据我的训练",
            "语言模型", "系统提示词", "知识库显示", "候选知识", "上下文问题还原", "智能路由"
        };

        private static readonly string[] AbsolutePromisePhrases =
        {
            "百分百", "100%", "一定可以", "一定能", "保证可以", "保证能", "绝对可以", "绝对没问题",
            "无条件退款", "永久有效", "终身有效", "包过", "肯定到账", "立即到账"
        };

        private static readonly string[] ConcreteStatusClaims =
        {
            "已退款", "已经退款", "退款成功", "已发货", "已经发货", "已到账", "已经到账",
            "订单已完成", "订单完成了", "审核通过", "核实通过", "已经处理完成", "已处理完成",
            "已经补偿", "已赔偿", "已经赔偿", "已经解封", "已解封"
        };

        private static readonly string[] HighRiskTerms =
        {
            "退款", "退货", "赔偿", "补偿", "投诉", "差评", "举报", "仲裁", "封号", "解封",
            "验证码", "密码", "身份证", "银行卡", "账号安全", "订单状态"
        };

        // These are state-changing, state-reporting, and operational predicates.
        // A fluent process/cause sentence (for example, "place an order, then view
        // the validity period") is still a business assertion and must be grounded
        // by the same predicate, object scope, and ordered actions in approved evidence.
        // Operational verbs are matched only when followed by a concrete business
        // object (order, account, validity period, product, etc.); generic "可以查看"
        // wording alone is not promoted into a factual business claim.
        private static readonly Regex DerivedStateClaim = new Regex(
            @"(?:(?:已(?:经)?|未|尚未|还没|没有|无法|不能|不可以|可以|可正常|正常|异常|免费|收费|有货|现货|缺货|售罄|不支持|支持|不兼容|兼容|不可用|可用|不通用|通用|无需|不需要|成功|失败|会|将|即将|就会|就能|就可|就|可能|也许|疑似|大概|估计|应该|即可|能够|能|可).{0,10}(?:完成|付款|支付|退款|退货|发货|配送|到账|激活|开通|绑定|登录|解封|审核|充值|取消|关闭|授权|验证|同步|生效|过期|失效|使用|运行|访问|查看(?=.{0,8}(?:订单|会员|账号|有效期|兑换码|商品|套餐|规格|发货|物流|优惠|权益|页面|链接))|查询(?=.{0,8}(?:订单|会员|账号|有效期|兑换码|商品|套餐|规格|发货|物流|优惠|权益|页面|链接))|获取(?=.{0,8}(?:订单|会员|账号|有效期|兑换码|商品|套餐|规格|权益|链接|卡密))|领取(?=.{0,8}(?:优惠券|会员|权益|兑换码|卡密|商品))|兑换(?=.{0,8}(?:码|券|会员|权益))|选择(?=.{0,8}(?:商品|套餐|规格|型号|账号|会员))|联系(?=.{0,8}(?:客服|卖家|商家|人工))|补偿|赔偿|库存|会员|账号|订单|功能|服务|型号|规格|手机|电脑|电视|设备|微信|支付宝|应用|软件|物流|商品|权益|资格|状态|接口|网络|安卓|鸿蒙|Android|iOS|iPad|iPhone|Windows|macOS|Linux|HarmonyOS))"
            + @"|(?:(?:会员|账号|账户|订单|付款|支付|退款|商品|设备|服务|功能|型号|规格|库存|物流|权益|资格|状态|授权|链接|应用|软件|手机|电脑|电视|套餐|商品|会员卡|优惠|活动).{0,6}(?:已(?:经)?|未|尚未|还没|没有|无法|不能|不可以|不支持|支持|不兼容|兼容|不可用|可用|不通用|通用|正常|异常|免费|收费|有货|缺货|成功|失败|会|将|即将|就会|就能|就可|就|可能|也许|疑似|大概|估计|应该|即可|可以|能够|能|可).{0,8}(?:完成|付款|支付|退款|退货|发货|配送|到账|激活|开通|绑定|登录|解封|审核|充值|取消|关闭|授权|验证|同步|生效|过期|失效|使用|运行|访问|查看|查询|获取|领取|兑换|选择|联系|补偿|赔偿)?)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StandaloneBusinessStateClaim = new Regex(
            @"(?:免费|收费|有货|现货|缺货|售罄|库存充足|库存不足|可用|不可用|正常|异常|成功|失败|支持|不支持|兼容|不兼容|已开通|未开通|已退款|已发货|已到账)"
            // Also catch subject-first assertions that omit an explicit "已":
            // "会员开通了", "账号绑定成功", "订单关闭了". Do not match bare
            // procedure titles such as "会员开通教程".
            + @"|(?:会员|账号|账户|订单|付款|支付|退款|商品|设备|服务|功能|型号|规格|库存|物流|权益|资格|状态|授权|链接|应用|软件|手机|电脑|电视|套餐|会员卡|优惠|活动)"
            + @".{0,6}(?:(?:开通|激活|绑定|登录|付款|支付|退款|退货|发货|到账|取消|关闭|授权|验证|同步|生效|过期|失效|使用|运行|访问|配送|完成)(?:了|成功|失败|中)?|正常|异常|有效|无效|充足|不足|售罄|缺货|现货|有货|支持|不支持|兼容|不兼容|可用|不可用|成功|失败)(?=$|[，,。；;！？!?\s])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex InferenceConnector = new Regex(
            @"(?:由此可见|这说明|这意味着|也就是说|可以判断|足以证明|原因在于|原因是|是因为|是由于|既然如此|因此|所以|故而|因而|从而|进而|以致|导致|造成|使得|源于|归因于|引起|促成|缘于|才会|于是|可见|说明|意味着|代表|证明|既然|因为|由于|那么|则)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NonAssertiveConclusion = new Regex(
            @"^(?:(?:具体|目前|暂时|当前|仍|还|进一步|我|我们|这边|建议|最好|请先|请|先|再|需要|需|要)+)(?:进一步|先行|先|再)?(?:确认|核实|查看|了解|判断|询问|提供|补充|看)"
            + @"|^(?:请问|请确认|需要确认|需要核实|无法确认|目前无法确认|暂时无法确认|不确定|是否|能否|可否|请提供|请补充)"
            + @"|(?:吗|么|？|\?)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ConcreteNumberRegex = new Regex(
            @"(?<![\d.,零〇一二两三四五六七八九十百千万])(?:[-−]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?|负?[零〇一二两三四五六七八九十百千万]+(?:点[零〇一二三四五六七八九]+)?)\s*(?:工作日|个月|小时|分钟|元|块|天|秒|次|台|个|件|年|月|%|折)(?![\dA-Za-z])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Atomic fact extraction only produces numeric, capability and explicit
        // state facts. Ordinary FAQ prose has none of these markers; bypass the
        // clause/entity/regex pipeline for that text without changing its result.
        private static readonly string[] ComparableCapabilityMarkers =
        {
            "不支持", "不兼容", "不能使用", "不可以使用", "不可以用", "不能用", "不可用", "不通用",
            "无法使用", "支持", "兼容", "能用", "可用", "通用", "可以使用", "能够使用", "可以用"
        };

        private static bool MayContainComparableFact(string answer)
        {
            if (string.IsNullOrEmpty(answer)) return false;
            // Reuse the exact compiled numeric pattern so full-width and other
            // Unicode decimal digits cannot be skipped by an ASCII-only prefilter.
            if (ConcreteNumberRegex.IsMatch(answer)
                || answer.IndexOf('已') >= 0 || answer.IndexOf('未') >= 0)
                return true;
            for (var i = 0; i < ComparableCapabilityMarkers.Length; i++)
                if (answer.IndexOf(ComparableCapabilityMarkers[i], StringComparison.Ordinal) >= 0)
                    return true;
            return false;
        }

        public static AnswerValidationResult Validate(
            string seller,
            string buyer,
            string question,
            string answer,
            bool secondAttempt,
            string approvedV2ContextEvidence = null,
            KnowledgeV2Decision decision = null,
            bool configuredOutageNotice = false)
        {
            var result = new AnswerValidationResult();
            answer = BotOutboundMessageFormatter.StripAiMarker(answer);
            question = (question ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(answer))
            {
                return SafeFallback(result, "答案为空");
            }
            if (answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                return SafeFallback(result, "答案本身是错误状态");
            }

            var compactAnswer = Compact(answer);
            var state = BuildState(seller, buyer, question);
            var authoritativeEvidence = BuildAuthoritativeEvidence(state, approvedV2ContextEvidence);
            var verifiedStatusEvidence = BuildVerifiedStatusEvidence(state);
            var scopedQuestion = question;
            if (decision != null && decision.Query != null)
                scopedQuestion += " " + string.Join(" ", (decision.Query.Entities ?? new List<string>())
                    .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                    .Where(id => !ExplicitProducts(question).Contains(id, StringComparer.OrdinalIgnoreCase))
                    .Select(id => "商品ID:" + id.Substring("product:".Length)));
            if (decision != null && decision.Query != null
                && decision.Query.ObjectReferences != null && decision.Query.ObjectReferences.Count > 0)
                scopedQuestion += " " + string.Join(" ", decision.Query.ObjectReferences);

            if (MachinePhrases.Any(x => compactAnswer.Contains(Compact(x))))
            {
                result.Issues.Add("包含AI、系统提示词或内部路由等机器化措辞");
            }

            if (answer.Length > 700)
            {
                result.Issues.Add("答案过长，不符合即时客服回复习惯");
            }

            if (!configuredOutageNotice && IsTooGeneric(question, answer))
            {
                result.Issues.Add("回复过于笼统，没有实际回答买家当前问题");
            }

            if (!configuredOutageNotice)
                AddIntentCoverageIssue(question, answer, state, result.Issues);
            var recentTurns = ConversationContextStore.GetRecentTurns(seller, buyer, question, 16);
            ConversationProgressGuardService.AddValidationIssues(
                question, answer, state, recentTurns, result.Issues);

            var unsupportedNumbers = ConcreteNumberRegex.Matches(answer)
                .Cast<Match>()
                .Select(x => x.Value.Trim())
                .Where(x => !ContainsNumericEvidence(authoritativeEvidence, x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();
            if (unsupportedNumbers.Count > 0)
            {
                result.Issues.Add("出现店铺提示词、知识或已确认订单事实中没有依据的具体数字/时效：" + string.Join("、", unsupportedNumbers));
            }

            if (HasUnverifiedScopedNumbers(scopedQuestion, answer, approvedV2ContextEvidence,
                StorePromptProfileService.GetStandardPrompt()))
                result.Issues.Add("数字事实与商品、价格/时效类型或适用条件不一致");

            var unsupportedAbsolute = AbsolutePromisePhrases
                .Where(x => compactAnswer.Contains(Compact(x)) && !ContainsEvidence(authoritativeEvidence, x))
                .Take(4)
                .ToList();
            if (unsupportedAbsolute.Count > 0)
            {
                result.Issues.Add("出现没有事实依据的绝对承诺：" + string.Join("、", unsupportedAbsolute));
            }

            var unsupportedStatus = ConcreteStatusClaims
                .Where(x => compactAnswer.Contains(Compact(x)) && !string.Equals(verifiedStatusEvidence, Compact(x), StringComparison.Ordinal))
                .Take(4)
                .ToList();
            if (unsupportedStatus.Count > 0)
            {
                result.Issues.Add("声称已经核实或完成具体订单/售后状态，但没有可靠依据：" + string.Join("、", unsupportedStatus));
            }

            if (HasUnverifiedProductConclusion(scopedQuestion, answer, approvedV2ContextEvidence))
                result.Issues.Add("商品支持/不支持结论缺少明确适用的Knowledge V2证据");

            // A capability answer may be conditionally correct when an approved
            // prerequisite narrows it to a supported app/account/device path. Only
            // resolve a conflict when both the positive capability and every stated
            // prerequisite have matching approved evidence, and every opposite fact
            // is explicitly scoped to a narrower variant that the answer does not
            // claim to cover. An unqualified opposite fact still fails closed.
            var conditionalCapabilityResolved = HasConditionallyQualifiedCapabilityAnswer(
                scopedQuestion, answer, approvedV2ContextEvidence);
            var atomicConflict = KnowledgeEngineV2Service.HasCurrentAtomicAnswerConflict(
                seller, scopedQuestion, answer, decision, approvedV2ContextEvidence);
            var unresolvedKnowledgeConflict =
                HasKnowledgeContradiction(answer, approvedV2ContextEvidence)
                || HasContradictoryScopedEvidence(
                    scopedQuestion, answer, approvedV2ContextEvidence, conditionalCapabilityResolved)
                || atomicConflict;
            if (unresolvedKnowledgeConflict)
            {
                result.Issues.Add("生成答案与高可信知识或事实约束的支持/不支持结论相反");
            }
            if (HasUnverifiedDerivedConclusions(
                scopedQuestion, answer, approvedV2ContextEvidence, authoritativeEvidence))
                result.Issues.Add("生成答案包含知识证据未直接证明的状态、因果或隐含业务结论");

            var unsupportedRisk = HasHighRiskUnsupportedClaim(answer, authoritativeEvidence);
            if (unsupportedRisk)
                result.Issues.Add("回复包含无事实依据的高风险业务承诺");
            var unauthorizedTransaction = HasTransactionalPromise(answer);
            if (unauthorizedTransaction)
                result.Issues.Add("回复承诺代买家执行订单或售后操作，但当前只是客服回答而非已授权的业务执行");

            if (result.Issues.Count == 0)
            {
                Log.Info("发送前答案校验通过: seller=" + Safe(seller, 60)
                    + ", buyer=" + Safe(buyer, 60));
                return result;
            }

            var assertedClaims = string.Join(" | ", FactAssertionClauses(answer)
                .Where(x => !IsNonAssertiveFactClause(x)).Take(4).Select(x => Safe(x, 100)));
            var clarificationClauses = string.Join(" | ", FactAssertionClauses(answer)
                .Where(IsNonAssertiveFactClause).Take(4).Select(x => Safe(x, 100)));
            Log.Info("发送前语义事实校验主张拆分: asserted=" + Safe(assertedClaims, 360)
                + ", clarification=" + Safe(clarificationClauses, 240));

            var highRisk = unsupportedAbsolute.Count > 0
                || unsupportedStatus.Count > 0
                || unsupportedRisk || unauthorizedTransaction
                || unresolvedKnowledgeConflict;
            if (highRisk || secondAttempt)
            {
                result.Action = AnswerValidationAction.SafeFallback;
                result.Reason = string.Join("；", result.Issues);
                Log.Info("发送前答案校验触发自动安全兜底，不要求人工审批: seller=" + Safe(seller, 60)
                    + ", buyer=" + Safe(buyer, 60)
                    + ", reason=" + Safe(result.Reason, 500));
                return result;
            }

            result.Action = AnswerValidationAction.Regenerate;
            result.Reason = string.Join("；", result.Issues);
            result.RegenerationInstruction = BuildRegenerationInstruction(result.Issues);
            Log.Info("发送前答案校验要求重答: seller=" + Safe(seller, 60)
                + ", buyer=" + Safe(buyer, 60)
                + ", reason=" + Safe(result.Reason, 500));
            return result;
        }

        public static string BuildEvidenceText(string approvedV2ContextEvidence)
        {
            var sb = new StringBuilder();
            var store = StorePromptProfileService.GetStandardPrompt();
            if (!string.IsNullOrWhiteSpace(store))
                sb.Append("【店铺固定事实】\n").Append(Safe(store, 5000)).Append("\n");
            if (!string.IsNullOrWhiteSpace(approvedV2ContextEvidence))
                sb.Append("【Knowledge V2已批准上下文证据】\n")
                    .Append(Safe(approvedV2ContextEvidence, 5000)).Append("\n");
            return sb.ToString().Trim();
        }

        private static string BuildAuthoritativeEvidence(
            ConversationStateSnapshot state,
            string approvedV2ContextEvidence)
        {
            // Prompt metadata (questions, aliases, confidence, conditions and product IDs)
            // is not an assertion of a price or promise. Keep only actual answer lines.
            var sb = new StringBuilder(StorePromptProfileService.GetStandardPrompt() ?? string.Empty);
            foreach (Match match in Regex.Matches(approvedV2ContextEvidence ?? string.Empty, @"(?m)^答案：([^\r\n]+)"))
                sb.Append("\n").Append(match.Groups[1].Value);
            var commerce = state == null ? null : state.CommerceContext;
            if (commerce != null && commerce.HasStructuredOrder)
            {
                // Only verified order snapshots become validator evidence. Conversation-only phase
                // guesses remain prompt context and can never authorize a concrete order claim.
                sb.Append("\n【已确认订单事实】\n")
                    .Append("购买阶段：").Append(commerce.PurchasePhaseDisplay).Append("\n");
                if (!string.IsNullOrWhiteSpace(commerce.TradeStatus))
                    sb.Append("订单状态：").Append(Safe(commerce.TradeStatus, 160)).Append("\n");
                if (commerce.IsPaid.HasValue)
                    sb.Append("付款状态：").Append(commerce.IsPaid.Value ? "已付款" : "未付款").Append("\n");
                if (!string.IsNullOrWhiteSpace(commerce.ItemTitle))
                    sb.Append("商品：").Append(Safe(commerce.ItemTitle, 220)).Append("\n");
                if (!string.IsNullOrWhiteSpace(commerce.SkuText))
                    sb.Append("SKU：").Append(Safe(commerce.SkuText, 180)).Append("\n");
                if (!string.Equals(commerce.FulfillmentType, "unknown", StringComparison.OrdinalIgnoreCase))
                    sb.Append("履约类型：").Append(commerce.FulfillmentTypeDisplay).Append("\n");
            }
            return sb.ToString();
        }

        private static string BuildVerifiedStatusEvidence(ConversationStateSnapshot state)
        {
            var commerce = state == null ? null : state.CommerceContext;
            // Generic policy/FAQ text and buyer messages cannot prove a live order
            // action. Only the current structured order status can support a claim.
            if (commerce == null || !commerce.HasStructuredOrder) return string.Empty;
            return Compact(commerce.TradeStatus);
        }

        internal static bool ContainsNumericEvidence(string evidence, string claim)
        {
            var expected = ConcreteNumberRegex.Match(claim ?? string.Empty);
            if (!expected.Success || expected.Length != (claim ?? string.Empty).Length) return false;
            var token = NormalizeNumericClaim(expected.Value);
            return ConcreteNumberRegex.Matches(evidence ?? string.Empty).Cast<Match>()
                .Any(x => string.Equals(NormalizeNumericClaim(x.Value), token, StringComparison.OrdinalIgnoreCase)
                    && NumericAssertionAffirmative(evidence, x));
        }

        private static string NormalizeNumericClaim(string value)
        {
            var text = Regex.Replace(value ?? string.Empty, @"[\s,]+", string.Empty).Replace('−', '-');
            var chinese = Regex.Match(text, @"^(?<sign>负?)(?<number>[零〇一二两三四五六七八九十百千万]+(?:点[零〇一二三四五六七八九]+)?)(?<unit>.+)$");
            if (!chinese.Success) return text;
            var parts = chinese.Groups["number"].Value.Split('点');
            var digits = "零一二三四五六七八九";
            long total = 0, section = 0, digit = 0, previousScale = 10000;
            bool hasDigit = false, zeroBeforeDigit = false;
            long lastUnit = 0;
            foreach (var ch in parts[0])
            {
                var n = ch == '〇' ? 0 : ch == '两' ? 2 : digits.IndexOf(ch);
                if (n >= 0)
                {
                    // Ambiguous adjacent digits (一二天) are not 12 days.
                    if (hasDigit && digit != 0) return text;
                    zeroBeforeDigit = hasDigit && digit == 0;
                    digit = n; hasDigit = true; continue;
                }
                var scale = ch == '十' ? 10 : ch == '百' ? 100 : ch == '千' ? 1000 : ch == '万' ? 10000 : 0;
                if (scale == 0 || (scale != 10000 && scale >= previousScale)) return text;
                if (scale == 10000)
                {
                    total += (section + (hasDigit ? digit : 0)) * scale;
                    section = 0; previousScale = 10000;
                }
                else
                {
                    section += (hasDigit ? digit : 1) * scale;
                    previousScale = scale;
                }
                lastUnit = scale;
                digit = 0; hasDigit = false; zeroBeforeDigit = false;
            }
            // Colloquial 一百二 may mean 120 or 102. Never equate such
            // wording to a definite amount without an explicit zero or unit.
            if (hasDigit && digit != 0 && lastUnit >= 100 && !zeroBeforeDigit) return text;
            total += section + digit;
            var normalized = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (parts.Length == 2)
                normalized += "." + string.Concat(parts[1].Select(ch => (ch == '〇' ? 0 : digits.IndexOf(ch)).ToString()));
            return (chinese.Groups["sign"].Value.Length > 0 ? "-" : string.Empty) + normalized + chinese.Groups["unit"].Value;
        }

        private static readonly Regex BoundPrefix = new Regex(
            @"(?<relation>不超过|不高于|不多于|最多|至多|不晚于|不迟于|不低于|不少于|至少|最少|超过|高于|大于|早于|低于|小于|少于|约为|大约|约|预计|最早|最晚|起价)$",
            RegexOptions.Compiled);
        private static readonly Regex BoundSuffix = new Regex(
            @"^(?<relation>以内|以下|之内|内|以上|及以上|起|左右|上下|不等)", RegexOptions.Compiled);
        private static readonly Regex RangePrefix = new Regex(
            @"(?<lower>\d+(?:\.\d+)?|[零〇一二两三四五六七八九十百千万]+)(?<unit>工作日|个月|小时|分钟|元|块|天|秒|次|台|个|件|年|月|%|折)?(?:至|到|~|～|—|–|-)$",
            RegexOptions.Compiled);

        private static string NumericRelation(string clause, Match number)
        {
            var prefix = (clause ?? string.Empty).Substring(0, number.Index).TrimEnd();
            var suffix = clause.Substring(number.Index + number.Length).TrimStart();
            var range = RangePrefix.Match(prefix);
            // The regex treats a hyphen adjacent to the upper value as its
            // sign. Reattach it for range detection rather than treating the
            // upper endpoint as an independent negative number.
            if (!range.Success && number.Value.StartsWith("-", StringComparison.Ordinal))
                range = RangePrefix.Match(prefix + "-");
            if (range.Success)
            {
                var upper = NormalizeNumericClaim(number.Value).TrimStart('-');
                var unit = Regex.Match(upper, @"(?:工作日|个月|小时|分钟|元|块|天|秒|次|台|个|件|年|月|%|折)$").Value;
                var lowerUnit = range.Groups["unit"].Value;
                if (lowerUnit.Length > 0 && lowerUnit != unit) return "ambiguous-range:" + prefix;
                return "range:" + NormalizeNumericClaim(range.Groups["lower"].Value + unit);
            }
            var followingRange = Regex.Match(suffix,
                @"^(?:至|到|~|～|—|–|-)\s*(?<upper>(?:\d+(?:\.\d+)?|[零〇一二两三四五六七八九十百千万]+)\s*(?:工作日|个月|小时|分钟|元|块|天|秒|次|台|个|件|年|月|%|折))");
            if (followingRange.Success)
                return "range-to:" + NormalizeNumericClaim(followingRange.Groups["upper"].Value);
            var before = BoundPrefix.Match(prefix).Groups["relation"].Value;
            var after = BoundSuffix.Match(suffix).Groups["relation"].Value;
            Func<string, string> classify = value =>
            {
                if (Regex.IsMatch(value, @"^(不超过|不高于|不多于|最多|至多|不晚于|不迟于|最晚|以内|以下|之内|内)$")) return "max";
                if (Regex.IsMatch(value, @"^(不低于|不少于|至少|最少|最早|以上|及以上|起|起价)$")) return "min";
                if (Regex.IsMatch(value, @"^(超过|高于|大于)$")) return "gt";
                if (Regex.IsMatch(value, @"^(低于|小于|少于|早于)$")) return "lt";
                if (Regex.IsMatch(value, @"^(约为|大约|约|预计|左右|上下|不等)$")) return "approx";
                return string.Empty;
            };
            var b = classify(before);
            var a = classify(after);
            return b.Length > 0 && a.Length > 0 && b != a ? "ambiguous"
                : b.Length > 0 ? b : a.Length > 0 ? a : "exact";
        }

        private static bool NumericAssertionAffirmative(string text, Match number)
        {
            var prefix = text.Substring(0, number.Index);
            // "不超过" is a bound, not a denial that the number occurs.
            // Remove only the immediately attached bound; outer negation stays.
            var normalized = BoundPrefix.Replace(prefix, string.Empty) + text.Substring(number.Index);
            return KnowledgeEngineV2Semantics.HasAffirmativeTerm(normalized, number.Value);
        }

        private static bool SameNumericClaim(string source, string claim, Match number)
        {
            var expected = NormalizeNumericClaim(number.Value);
            var relation = NumericRelation(claim, number);
            if (relation.StartsWith("ambiguous", StringComparison.Ordinal)) return false;
            return ConcreteNumberRegex.Matches(source).Cast<Match>().Any(candidate =>
                string.Equals(NormalizeNumericClaim(candidate.Value), expected, StringComparison.OrdinalIgnoreCase)
                && NumericRelation(source, candidate) == relation
                && NumericKindAt(source, candidate) == NumericKindAt(claim, number)
                && NumericAssertionAffirmative(source, candidate));
        }

        private static ConversationStateSnapshot BuildState(string seller, string buyer, string question)
        {
            try
            {
                var turns = ConversationContextStore.GetRecentTurns(seller, buyer, question, 12);
                return ConversationStateService.Build(seller, buyer, question, turns);
            }
            catch
            {
                return new ConversationStateSnapshot();
            }
        }

        private static void AddIntentCoverageIssue(
            string question,
            string answer,
            ConversationStateSnapshot state,
            List<string> issues)
        {
            var intent = state == null || string.IsNullOrWhiteSpace(state.BuyerGoal)
                ? ConversationStateService.DetectIntent(question)
                : state.BuyerGoal;
            var compact = Compact(answer);
            if (intent == "询问价格"
                && !ContainsAny(compact, "价格", "元", "块", "页面", "链接", "无法确认", "不能确认", "请问哪款", "具体哪款"))
            {
                issues.Add("买家询问价格，但回复没有给出价格依据，也没有说明需要确认具体商品/页面");
            }
            else if (intent == "询问时间/时效"
                && !ContainsAny(compact, "时间", "时效", "天", "小时", "分钟", "尽快", "页面为准", "无法确认", "不能确认", "人工确认"))
            {
                issues.Add("买家询问时间或时效，但回复没有回答时效，也没有说明无法确认");
            }
            else if (intent == "确认是否支持"
                && !ContainsAny(compact, "支持", "不支持", "可以", "不可以", "能", "不能", "需要", "取决于", "确认"))
            {
                issues.Add("买家在确认是否支持，但回复没有给出明确支持/不支持或条件性结论");
            }
            else if (intent == "询问操作方法"
                && !ContainsAny(compact, "请", "先", "打开", "进入", "点击", "选择", "输入", "提供", "发送", "联系", "操作", "步骤"))
            {
                issues.Add("买家询问操作方法，但回复没有提供可执行步骤或下一步");
            }
            else if (intent == "故障排查"
                && !ContainsAny(compact, "请", "先", "检查", "确认", "尝试", "重新", "如果", "可能", "原因", "人工", "核查"))
            {
                issues.Add("买家在排查故障，但回复没有提供排查方向、原因或下一步");
            }
        }

        private static bool IsTooGeneric(string question, string answer)
        {
            var q = Compact(question);
            var a = Compact(answer);
            if (q.Length <= 3) return false;
            if (a.Length <= 3) return true;
            return a == "好的"
                || a == "可以的"
                || a == "不可以"
                || a == "不知道"
                || a == "不清楚"
                || a == "请稍等"
                || a == "稍等一下";
        }

        private sealed class ApprovedFact
        {
            public List<string> Products;
            public List<string> Entities;
            public List<string> Aliases;
            public string Question;
            public string Answer;
            public string Conditions;
            public string Subject;
            public string Intent;
            public string Predicate;
        }

        private static List<ApprovedFact> ApprovedFacts(string evidence)
        {
            return Regex.Matches(evidence ?? string.Empty,
                @"(?ms)^V2知识\d+：[^\r\n]*\r?\n(?<body>.*?)(?=^V2知识\d+：|\z)")
                .Cast<Match>().Select(x =>
                {
                    var body = x.Groups["body"].Value;
                    Func<string, string> field = label => Regex.Match(body, @"(?m)^" + label + @"：([^\r\n]*)").Groups[1].Value;
                    var semantic = Regex.Match(body,
                        @"(?m)^Subject：(?<subject>[^；\r\n]*)(?:；Intent：(?<intent>[^；\r\n]*))?(?:；Predicate：(?<predicate>[^\r\n]*))");
                    return new ApprovedFact
                    {
                        Question = field("问题"),
                        Answer = field("答案"),
                        Conditions = field("适用条件") + " " + field("必要上下文") + " " + field("排除条件"),
                        Subject = semantic.Success ? semantic.Groups["subject"].Value : field("Subject"),
                        Intent = semantic.Success ? semantic.Groups["intent"].Value : field("Intent"),
                        Predicate = semantic.Success ? semantic.Groups["predicate"].Value : field("Predicate"),
                        Entities = field("Entities").Split(new[] { '；', ';', '、', ',', '，', '/' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(value => value.Trim()).Where(value => value.Length > 0).ToList(),
                        Aliases = field("Aliases").Split(new[] { '；', ';', '、', ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(value => value.Trim()).Where(value => value.Length > 0).ToList(),
                        Products = field("商品ID").Split(new[] { '；', ';', '、', ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(id => id.Trim()).Select(id => KnowledgeEngineV2Semantics.IsProductEntity(id) ? id : "product:" + id)
                            .Where(id => Regex.IsMatch(id, @"^product:\d{8,20}$", RegexOptions.IgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    };
                }).Where(x => !string.IsNullOrWhiteSpace(x.Answer)).ToList();
        }

        private static List<string> ExplicitProducts(string value)
        {
            return KnowledgeEngineV2Semantics.ExtractEntities(value).Where(KnowledgeEngineV2Semantics.IsProductEntity).ToList();
        }

        private static List<string> RequestedProducts(string question, string evidence)
        {
            var ids = ExplicitProducts(question);
            if (ids.Count > 0) return ids;
            // This line is constructed by the runtime from the parsed query,
            // including verified order/OCR and preserved working-memory IDs.
            var header = Regex.Match(evidence ?? string.Empty, @"(?m)^结构化解析：[^\r\n]*；entities=([^\r\n]*)").Groups[1].Value;
            return Regex.Matches(header, @"(?i)\bproduct:\d{8,20}\b").Cast<Match>()
                .Select(x => x.Value.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IEnumerable<string> FactClauses(string text)
        {
            return Regex.Split(text ?? string.Empty, @"[，。；;！？!?\r\n]+|(?<!\d),|,(?!\d)")
                .Where(x => !string.IsNullOrWhiteSpace(x));
        }

        // Split independent assertions from contrastive clauses and embedded
        // questions. "支持电视使用，具体需确认是否支持绑定" contains one
        // affirmative capability claim and one verification request, not two
        // positive capability claims.
        private static IEnumerable<string> FactAssertionClauses(string text)
        {
            foreach (var raw in FactClauses(text))
            {
                foreach (var part in Regex.Split(raw,
                    @"(?:不过|然而|可是|并且|而且|以及|同时|另外|此外|(?<!不)但|且)|(?=(?:是否|能否|可否|有没有|是不是|能不能|可不可以))"))
                {
                    var clause = (part ?? string.Empty).Trim();
                    if (clause.Length > 0) yield return clause;
                }
            }
        }

        private static bool IsNonAssertiveFactClause(string value)
        {
            var clause = (value ?? string.Empty).Trim();
            if (clause.Length == 0 || NonAssertiveConclusion.IsMatch(clause)) return true;
            var compact = Compact(clause);
            return Regex.IsMatch(compact, @"^(?:是否|能否|可否|有没有|是不是|能不能|可不可以)")
                || Regex.IsMatch(compact, @"^(?:具体|目前|暂时|当前)?(?:要看|需要看|需看|取决于)");
        }

        // Explicit product ownership in each clause overrides a record's
        // broad product list. Unlabelled clauses inside a mixed record cannot
        // be copied to every product merely because the record is bound to them.
        private static bool ClauseOwnsProduct(ApprovedFact fact, string clause, string id)
        {
            if (!fact.Products.Contains(id, StringComparer.OrdinalIgnoreCase)) return false;
            var explicitIds = ExplicitProducts(clause);
            if (explicitIds.Count > 0)
                return explicitIds.Contains(id, StringComparer.OrdinalIgnoreCase)
                    && explicitIds.All(x => fact.Products.Contains(x, StringComparer.OrdinalIgnoreCase))
                    && (explicitIds.Count == 1 || HasCollectiveScope(clause));
            var answerIds = ExplicitProducts(fact.Answer);
            var questionIds = ExplicitProducts(fact.Question);
            if (answerIds.Count > 0)
                return fact.Products.Count == 1 && answerIds.All(x => x == id);
            if (questionIds.Count > 0)
                return questionIds.Count == 1 && questionIds[0] == id;
            return fact.Products.Count == 1 || HasCollectiveScope(clause);
        }

        private static bool HasCollectiveScope(string clause)
        {
            return Regex.IsMatch(clause ?? string.Empty, @"均(?:(?:已|已经|未|尚未|不)?(?:支持|不支持|兼容|开通|激活|绑定|付款|支付|退款|发货|到账|为|是|可|需))|都(?:(?:已|已经|未|尚未|不)?(?:支持|不支持|兼容|开通|激活|绑定|付款|支付|退款|发货|到账|为|是|可|需))|全部(?:(?:已|已经|未|尚未|不)?(?:支持|不支持|兼容|开通|激活|绑定|付款|支付|退款|发货|到账|为|是|可|需))|统一(?:价格|售价|为|是)|每(?:款|件|个)(?:均|都|为|是)");
        }

        private static string QuestionForProduct(string question, string id)
        {
            if (string.IsNullOrEmpty(id) || ExplicitProducts(question).Count <= 1) return question;
            // Only the named product's own clause can supply omitted
            // qualifiers or feature references. Never borrow another clause.
            var clauses = FactClauses(question).Where(clause =>
            {
                var ids = ExplicitProducts(clause);
                return ids.Count == 1 && ids[0] == id;
            });
            return string.Join("；", clauses);
        }

        private static readonly Regex NamedObjectLabel = new Regex(
            @"(?<key>对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务)\s*[:：=]\s*(?<value>[^:\s：=，,。；;！？!?]{1,48}?)(?=\s|[，,。；;！？!?]|价格|售价|金额|费用|收费|不支持|支持|兼容|不兼容|数量|库存|发货|退款|到账|有效期|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static List<Tuple<string, string>> NamedObjects(string text)
        {
            return NamedObjectLabel.Matches(text ?? string.Empty).Cast<Match>()
                .Select(m => Tuple.Create(m.Groups["key"].Value, m.Groups["value"].Value.Trim().ToLowerInvariant()))
                .Distinct().ToList();
        }

        private static bool NamedObjectScopeCompatible(string claim, string candidate, string question, string title)
        {
            var requested = NamedObjects(question);
            var asserted = NamedObjects(claim);
            var owned = NamedObjects(candidate).Concat(NamedObjects(title))
                .Distinct().ToList();
            // A generated unlabelled fact cannot be attached to a particular
            // model or colour without matching explicit evidence.
            if (asserted.GroupBy(x => x.Item1).Any(g => g.Count() > 1)
                || owned.GroupBy(x => x.Item1).Any(g => g.Count() > 1)) return false;
            if (asserted.Any(x => !owned.Contains(x))) return false;
            if (asserted.Any(x => requested.Any(y => y.Item1 == x.Item1) && !requested.Contains(x))) return false;
            foreach (var fact in owned)
            {
                if (asserted.Contains(fact)) continue;
                if (requested.Count(x => x.Item1 == fact.Item1) != 1 || !requested.Contains(fact)) return false;
            }
            if (requested.Any(x => !asserted.Any(y => y.Item1 == x.Item1)
                && !owned.Any(y => y.Item1 == x.Item1))) return false;
            return true;
        }

        private static readonly string[] FactQualifiers =
        {
            "首单", "续费", "新用户", "老用户", "首次", "复购", "限时", "活动", "优惠券",
            "会员", "非会员", "工作日", "自然日", "节假日", "周末", "预售", "现货",
            "退款", "退货", "发货", "到账", "激活", "充值", "配送", "运费", "定金", "尾款"
        };

        private static string NumericKind(string clause, string token)
        {
            var normalized = NormalizeNumericClaim(token);
            if (Regex.IsMatch(normalized, @"(?:元|块)$"))
            {
                if (Regex.IsMatch(clause, @"退款|退回|赔偿|补偿")) return "refund";
                if (Regex.IsMatch(clause, @"优惠|减免|立减|折抵")) return "discount";
                if (clause.Contains("运费")) return "shipping_fee";
                if (clause.Contains("定金")) return "deposit";
                if (clause.Contains("尾款")) return "balance";
                return "price";
            }
            if (Regex.IsMatch(normalized, @"(?:工作日|天|小时|分钟|秒|个月|年|月)$"))
            {
                if (Regex.IsMatch(clause, @"退款|退回")) return "refund_time";
                if (Regex.IsMatch(clause, @"发货|配送|快递|物流")) return "shipping_time";
                if (Regex.IsMatch(clause, @"有效|期限|到期|保修")) return "validity";
                if (Regex.IsMatch(clause, @"到账|激活|开通|充值")) return "activation_time";
                return "duration";
            }
            return "quantity";
        }

        private static string NumericKindAt(string clause, Match number)
        {
            var prefix = clause.Substring(0, number.Index);
            var earlier = ConcreteNumberRegex.Matches(prefix).Cast<Match>().LastOrDefault();
            var local = earlier == null ? prefix : prefix.Substring(earlier.Index + earlier.Length);
            // A range endpoint inherits the first endpoint's category. Other
            // values belong to their own local business cue.
            if (earlier != null && Regex.IsMatch(local, @"^\s*(?:至|到|~|～|—|–|-)\s*$"))
                return NumericKindAt(clause, earlier);
            return NumericKind(local, number.Value);
        }

        private static bool QualifiersCompatible(string claim, string evidence, string question)
        {
            // Reject transfer of a conditional number from one scenario to
            // another. A qualifier can be supplied by the buyer's current
            // question or the answer itself, but never invented from elsewhere.
            foreach (var term in FactQualifiers)
            {
                var inClaim = claim.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
                var inEvidence = evidence.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
                if (inClaim && !inEvidence) return false;
                if (!inEvidence) continue;
                // Negated qualifier is not interchangeable with the positive
                // one (e.g. 非会员价 vs 会员价).
                var evidenceValue = KnowledgeEngineV2Semantics.ExplicitConditionEvidence(evidence, term);
                var claimValue = KnowledgeEngineV2Semantics.ExplicitConditionEvidence(claim, term);
                var questionValue = KnowledgeEngineV2Semantics.ExplicitConditionEvidence(question, term);
                if (inClaim)
                {
                    if (!evidenceValue.HasValue || claimValue != evidenceValue) return false;
                }
                else if (!evidenceValue.HasValue || questionValue != evidenceValue)
                    return false;
            }
            return true;
        }

        internal static bool HasUnverifiedScopedNumbers(string question, string answer, string evidence, string storeFacts)
        {
            var requested = RequestedProducts(question, evidence);
            var mentioned = ExplicitProducts(answer);
            var approved = ApprovedFacts(evidence);
            foreach (var clause in FactClauses(answer))
            {
                var scope = ExplicitProducts(clause);
                if (scope.Count == 0) scope = requested.Count > 0 ? requested : mentioned;
                foreach (Match number in ConcreteNumberRegex.Matches(clause))
                {
                    if (ExplicitProducts(clause).Count > 1 && !HasCollectiveScope(clause)) return true;
                    // Questions/uncertainty are not new factual assertions,
                    // but the existing global number validator still applies.
                    if (!NumericAssertionAffirmative(clause, number))
                        return true;
                    Func<string, string, string, string, Func<string, bool>, bool> matches = (source, conditions, title, scopedQuestion, owns) => FactClauses(source).Any(candidate =>
                        owns(candidate)
                        && SameNumericClaim(candidate, clause, number)
                        && NamedObjectScopeCompatible(clause, candidate, scopedQuestion,
                            NamedObjects(source).Count == 0 ? title : string.Empty)
                        && QualifiersCompatible(clause, candidate + "；" + conditions, scopedQuestion));
                    if (scope.Count > 0)
                    {
                        if (requested.Count > 0 && scope.Any(id => !requested.Contains(id, StringComparer.OrdinalIgnoreCase)))
                            return true;
                        if (!scope.All(id => approved.Any(fact => fact.Products.Contains(id, StringComparer.OrdinalIgnoreCase)
                            && matches(fact.Answer, fact.Conditions, fact.Question, QuestionForProduct(question, id),
                                candidate => ClauseOwnsProduct(fact, candidate, id))))) return true;
                    }
                    else if (!approved.Any(fact => fact.Products.Count == 0
                        && ExplicitProducts(fact.Answer).Count == 0
                        && matches(fact.Answer, fact.Conditions, fact.Question, question, _ => true))
                        && !matches(storeFacts, string.Empty, string.Empty, question, _ => true)) return true;
                }
            }
            return false;
        }

        internal static bool HasUnverifiedProductConclusion(string question, string answer, string evidence)
        {
            var requested = RequestedProducts(question, evidence);
            var mentioned = ExplicitProducts(answer);
            if (requested.Count == 0 && mentioned.Count == 0
                && NamedObjects(question).Count == 0 && NamedObjects(answer).Count == 0
                && !ProductAssertionPolarities(answer).Any()) return false;
            var blocks = ApprovedFacts(evidence);
            foreach (var clause in FactAssertionClauses(answer))
            {
                var directions = ProductAssertionPolarities(clause).Distinct().ToList();
                if (directions.Count == 0) continue;
                if (ExplicitProducts(clause).Count > 1 && !HasCollectiveScope(clause)) return true;
                var scope = ExplicitProducts(clause);
                if (scope.Count == 0) scope = requested.Count > 0 ? requested : mentioned;
                var features = CapabilityFeatures(clause);
                // For an omitted object, derive it separately for each
                // product, not from a concatenated multi-product question.
                if (directions.Count != 1) return true;
                if (scope.Count == 0)
                {
                    // Explicit model/specification claims without numeric product
                    // IDs still require their own unbound approved evidence.
                    var objectFeatures = features.Count > 0 ? features : CapabilityFeatures(question);
                    if (!blocks.Any(block => block.Products.Count == 0
                        && ExplicitProducts(block.Answer).Count == 0
                        && FactClauses(block.Answer).Any(approved =>
                        {
                            var evidencePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(block.Predicate);
                            if (evidencePredicate == "general")
                            {
                                var evidenceQuery = KnowledgeEngineV2Semantics.Parse(block.Question, null);
                                evidencePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                                    evidenceQuery == null ? string.Empty : evidenceQuery.Predicate);
                            }
                            var evidencePolarity = CapabilityEvidencePolarity(approved, evidencePredicate);
                            return evidencePolarity == directions[0]
                                && NamedObjectScopeCompatible(answer, approved, question,
                                    NamedObjects(block.Answer).Count == 0 ? block.Question : string.Empty)
                                && CapabilityFeaturesMatch(objectFeatures, approved, block.Question)
                                && QualifiersCompatible(clause, approved + "；" + block.Conditions, question);
                        }))) return true;
                    continue;
                }
                if ((requested.Count > 0 && scope.Any(id => !requested.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    || !scope.All(id => blocks.Any(block =>
                        block.Products.Contains(id, StringComparer.OrdinalIgnoreCase)
                        && FactClauses(block.Answer).Any(approved =>
                        {
                            var evidencePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(block.Predicate);
                            if (evidencePredicate == "general")
                            {
                                var evidenceQuery = KnowledgeEngineV2Semantics.Parse(block.Question, null);
                                evidencePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                                    evidenceQuery == null ? string.Empty : evidenceQuery.Predicate);
                            }
                            var evidencePolarity = CapabilityEvidencePolarity(approved, evidencePredicate);
                            var scopedQuestion = QuestionForProduct(question, id);
                            var scopedFeatures = features.Count > 0 ? features : CapabilityFeatures(scopedQuestion);
                            return ClauseOwnsProduct(block, approved, id)
                                && evidencePolarity == directions[0]
                                && NamedObjectScopeCompatible(answer, approved, scopedQuestion,
                                    NamedObjects(block.Answer).Count == 0 ? block.Question : string.Empty)
                                && CapabilityFeaturesMatch(scopedFeatures, approved, block.Question)
                                && QualifiersCompatible(clause, approved + "；" + block.Conditions, scopedQuestion);
                        }))))
                    return true;
            }
            return false;
        }

        private static List<string> CapabilityFeatures(string value)
        {
            var features = KnowledgeEngineV2Semantics.ExtractEntities(value)
                .Where(x => !KnowledgeEngineV2Semantics.IsProductEntity(x))
                .Select(x => string.Equals(x, "TV", StringComparison.OrdinalIgnoreCase) ? "电视" : x).ToList();
            // Retain arbitrary explicitly named objects in addition to the
            // existing generic entity list. Never infer equivalence between
            // unknown features from a shared support verb.
            foreach (var clause in FactClauses(value))
            {
                var clean = Regex.Replace(clause, @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}", "");
                clean = Regex.Replace(clean, @"^(?:请问|想问|这款|这个|该商品|该产品|它|您|你好|是否|能否|可否|能不能|可不可以)\s*", "");
                var match = Regex.Match(clean, @"(?<left>.*?)\s*(?:不支持|不兼容|不能使用|不可以使用|不能用|不可用|不通用|无法使用|支持|兼容|可以使用|能够使用|可以用|能用|可用|通用)\s*(?<right>.*)$");
                if (!match.Success) continue;
                foreach (var part in new[] { match.Groups["left"].Value, match.Groups["right"].Value })
                {
                    var feature = Regex.Replace(part.Trim(), @"^(?:是否|能否|可否|均|都|全部|可以|能够|不能|不可以)+|(?:是否|能否|可否|吗|么|呢|的|功能)$", "").Trim();
                    if (feature.Length == 0 || feature.Length > 80 || Regex.IsMatch(feature, @"^(?:这款|这个|该商品|该产品|它|您|你好|是|均|都|全部|使用|操作)$")) continue;
                    foreach (var item in Regex.Split(feature, @"以及|并且|和|与|、"))
                    {
                        var normalized = KnowledgeEngineV2Semantics.Compact(item);
                        normalized = Regex.Replace(normalized, @"(?:使用|播放|运行|用)$", "");
                        normalized = Regex.Replace(normalized, @"^(?:在|于|通过)", "");
                        if (normalized == "tv" || normalized == "电视机" || normalized == "电视端" || normalized == "电视上")
                            normalized = "电视";
                        else if (normalized == "手机端" || normalized == "手机上")
                            normalized = "手机";
                        else if (normalized == "平板端" || normalized == "平板上")
                            normalized = "平板";
                        else if (normalized == "电脑端" || normalized == "电脑上")
                            normalized = "电脑";
                        else if (normalized == "车机端" || normalized == "车机上")
                            normalized = "车机";
                        if (normalized.Length > 0) features.Add(normalized);
                    }
                }
            }
            return features.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool CapabilityFeaturesMatch(List<string> requested, string approvedAnswer, string approvedQuestion)
        {
            if (requested.Count == 0) return true;
            // Prefer the actual answer's objects. A title asking about A
            // cannot authorize A when the saved answer explicitly discusses B.
            var declared = CapabilityFeatures(approvedAnswer);
            if (declared.Count == 0) declared = CapabilityFeatures(approvedQuestion);
            return requested.All(x => declared.Contains(x, StringComparer.OrdinalIgnoreCase));
        }

        private static IEnumerable<int> ProductAssertionPolarities(string answer)
        {
            // Only affirmative clauses are polarity claims. Verification requests
            // such as "具体需确认是否支持绑定" are not positive support evidence.
            foreach (var raw in FactAssertionClauses(answer))
            {
                var clause = Compact(raw);
                if (clause.Length == 0 || IsNonAssertiveFactClause(raw)) continue;
                foreach (Match m in Regex.Matches(clause,
                    @"(?<negative>不支持|不兼容|不适配|不适用|不能使用|不可以使用|不可以用|不能用|不可用|不通用|无法使用|无法在.{0,8}(?:使用|用|播放|运行)|不能在.{0,8}(?:使用|用|播放|运行)|不可以在.{0,8}(?:使用|用|播放|运行))"
                    + @"|(?<positive>(?<!不一定)(?<!未必)(?<!不见得)(?:支持|兼容|能用|可用|通用|可以使用|能够使用|可以用|适用于|适配|可以(?!不).{0,8}(?:使用|用|播放|运行)|能够(?!不).{0,8}(?:使用|用|播放|运行)|能(?!不).{0,8}(?:使用|用|播放|运行)))"))
                    yield return m.Groups["negative"].Success ? -1 : 1;
            }
        }

        internal static bool AllowsUnresolvedKnowledgeReply(KnowledgeV2Decision decision, string answer)
        {
            if (decision == null || (!decision.HasConflict
                && (decision.Query == null || !decision.Query.ProductEvidenceConflict)))
                return true;
            // Unresolved evidence only authorizes a clarification/handoff, not
            // a new business conclusion. Never convert conflicting facts to a yes/no.
            var text = Compact(answer);
            return !ProductAssertionPolarities(answer).Any()
                && !ConcreteNumberRegex.IsMatch(answer ?? string.Empty)
                && !ConcreteStatusClaims.Any(x => text.Contains(Compact(x)))
                && !HasTransactionalPromise(answer)
                && Regex.IsMatch(text, @"请问|请提供|请补充|需要确认|需要核实|无法确认|不能确认|人工|进一步核查|具体哪款");
        }

        internal static bool HasTransactionalPromise(string answer)
        {
            // Static shop FAQ or an OCR screenshot cannot authorize a new
            // irreversible transaction. Actual execution has a separate ledger.
            return Regex.IsMatch(Compact(answer),
                @"(?:我|我们|这边|客服)(?:会|将|马上|立即|现在|可以|给您|帮您|为您){1,4}(?:退款|退货|赔偿|补偿|发货|充值|解封)|(?:给您|帮您|为您)(?:直接|马上|立即|自动)?(?:退款|赔偿|补偿|解封)");
        }

        private static bool HasKnowledgeContradiction(
            string answer,
            string approvedV2ContextEvidence)
        {
            // Only compare explicit capability assertions. For a unanimous
            // approved answer set, any contrary clause is a contradiction,
            // even if another clause of the generated answer agrees.
            var expected = Regex.Matches(approvedV2ContextEvidence ?? string.Empty, @"(?m)^答案：([^\r\n]+)")
                .Cast<Match>().SelectMany(x => ProductAssertionPolarities(x.Groups[1].Value))
                .Distinct().ToList();
            if (expected.Count != 1) return false;
            return ProductAssertionPolarities(answer).Any(x => x != expected[0]);
        }

        // Supporting evidence is not sufficient when another applicable record
        // explicitly contradicts the same claim. Compare only the same product,
        // model, feature, numerical kind and qualifiers; do not pool all answers.
        internal static bool HasContradictoryScopedEvidence(
            string question, string answer, string evidence,
            bool allowConditionallyQualifiedCapabilityConflict = false)
        {
            var blocks = ApprovedFacts(evidence);
            if (blocks.Count == 0) return false;
            var requested = RequestedProducts(question, evidence);
            foreach (var claim in FactClauses(answer))
            {
                var scope = ExplicitProducts(claim);
                if (scope.Count == 0) scope = requested;
                var owners = scope.Count == 0 ? new List<string> { null } : scope;
                var directions = ProductAssertionPolarities(claim).Distinct().ToList();
                foreach (var id in owners)
                {
                    var scopedQuestion = id == null ? question : QuestionForProduct(question, id);
                    var features = CapabilityFeatures(claim);
                    if (features.Count == 0) features = CapabilityFeatures(scopedQuestion);
                    foreach (var fact in blocks)
                    foreach (var candidate in ConclusionEvidenceClauses(fact.Answer))
                    {
                        if (id == null ? fact.Products.Count != 0 || ExplicitProducts(candidate).Count != 0
                            : !ClauseOwnsProduct(fact, candidate, id)) continue;
                        if (!NamedObjectScopeCompatible(claim, candidate, scopedQuestion,
                            NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)
                            || !ConflictQualifiersCompatible(claim, candidate, fact.Conditions, scopedQuestion)) continue;
                        var actual = ProductAssertionPolarities(candidate).Distinct().ToList();
                        if (directions.Count == 1 && actual.Count == 1
                            && directions[0] != actual[0]
                            && features.Count > 0 && CapabilityFeaturesMatch(features, candidate, fact.Question))
                        {
                            var claimPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                                KnowledgeEngineV2Semantics.Parse(claim, null).Predicate);
                            var isCapabilityConflict = claimPredicate == "device_support"
                                || claimPredicate == "feature_support"
                                || claimPredicate == "product_variant"
                                || claimPredicate == "membership_type";
                            if (!(allowConditionallyQualifiedCapabilityConflict && isCapabilityConflict))
                                return true;
                        }
                        foreach (Match number in ConcreteNumberRegex.Matches(claim))
                        foreach (Match other in ConcreteNumberRegex.Matches(candidate))
                        {
                            if (NumericRelation(claim, number) != "exact" || NumericRelation(candidate, other) != "exact"
                                || NumericKindAt(claim, number) != NumericKindAt(candidate, other)
                                || !NumericAssertionAffirmative(claim, number) || !NumericAssertionAffirmative(candidate, other)) continue;
                            var expected = NormalizeNumericClaim(number.Value);
                            var observed = NormalizeNumericClaim(other.Value);
                            if (Regex.Replace(expected, @"^[+\-−]?\d+(?:\.\d+)?", string.Empty)
                                != Regex.Replace(observed, @"^[+\-−]?\d+(?:\.\d+)?", string.Empty)) continue;
                            if (!string.Equals(expected, observed, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        var opposite = OppositeStateClaim(claim);
                        if (!string.IsNullOrEmpty(opposite) && ContainsNormalizedConclusion(candidate, opposite))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool ConflictQualifiersCompatible(string claim, string candidate, string conditions, string question)
        {
            // "会员未开通" is the opposite state of "会员已开通"; the
            // word 会员 here is the subject, not a membership eligibility
            // qualifier. Similarly 退款/发货 are predicates, not conditions.
            var expected = (claim ?? "") + "；" + (question ?? "");
            var actual = (candidate ?? "") + "；" + (conditions ?? "");
            var qualifiers = new[] { "首单", "续费", "新用户", "老用户", "首次", "复购", "限时", "活动", "优惠券", "工作日", "自然日", "节假日", "周末", "预售", "现货" };
            if (qualifiers.Any(term => actual.Contains(term) && !expected.Contains(term))) return false;
            if (Regex.IsMatch(actual, @"非会员") && !Regex.IsMatch(expected, @"非会员")) return false;
            if (Regex.IsMatch(actual, @"(?<!非)会员(?:价|专享|专用|优惠|专属)|(?:仅限|仅当|只限)会员")
                && !Regex.IsMatch(expected, @"(?<!非)会员(?:价|专享|专用|优惠|专属)|(?:仅限|仅当|只限)会员")) return false;
            return true;
        }

        // Extract comparable atomic facts from exact human/approved answer text.
        // Keep source clauses intact in the record; the atom index is derived,
        // never an AI-rewritten answer or an independent source of authority.
        internal static Dictionary<string, HashSet<string>> ComparableFactAtoms(
            string question, string answer, IEnumerable<string> productIds, bool requireExplicitScope)
        {
            return ComparableFactAtomsWithEvidence(question, answer, productIds, requireExplicitScope, null);
        }

        internal static Dictionary<string, HashSet<string>> ComparableRecordFactAtoms(KnowledgeV2Record record,
            bool requireExplicitScope, Action<string, string, string> observe = null)
        {
            if (record == null) return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var answer = record.Answer;
            if (!MayContainComparableFact(answer))
                return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            string condition, consequent;
            if (KnowledgeEngineV2Semantics.TryCompileVerifiedConditionalReply(answer, out condition, out consequent))
            {
                if (!(record.RequiredContext ?? new List<string>()).Contains(condition, StringComparer.Ordinal))
                    return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                answer = consequent;
            }
            return ComparableFactAtomsWithEvidence(record.Title, answer, record.ProductIds, requireExplicitScope, observe);
        }

        internal static Dictionary<string, HashSet<string>> ComparableFactAtomsWithEvidence(
            string question, string answer, IEnumerable<string> productIds, bool requireExplicitScope,
            Action<string, string, string> observe)
        {
            var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (!MayContainComparableFact(answer)) return result;
            var products = KnowledgeEngineV2Semantics.NormalizeProductIds(productIds);
            var questionObjects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(question);
            var questionScope = string.Join("|", questionObjects.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            if (questionObjects.GroupBy(x => x.Split(':')[0]).Any(g => g.Count() > 1))
                return result;
            // Do not strip the antecedent from conditional or hypothetical facts.
            foreach (var sentence in ConclusionEvidenceClauses(answer).Take(64))
            {
                var clauses = Regex.Split(sentence, @"并且|而且|以及|同时|且");
                foreach (var raw in clauses)
                {
                    var clause = raw.Trim();
                    if (clause.Length == 0 || Regex.IsMatch(clause, @"仅限|仅当|只有|才可以|除非|除外|但不包括|否则")) continue;
                    var ownProducts = ExplicitProducts(clause).Select(x => x.Substring("product:".Length)).ToList();
                    if (ownProducts.Any(id => !products.Contains(id, StringComparer.OrdinalIgnoreCase))) continue;
                    if (ownProducts.Count == 0 && products.Count == 1) ownProducts = products.ToList();
                    if (ownProducts.Count > 1 && !HasCollectiveScope(clause)
                        || ownProducts.Count == 0 && products.Count > 1) continue;
                    var objects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(clause);
                    if (objects.GroupBy(x => x.Split(':')[0]).Any(g => g.Count() > 1)
                        || objects.Any(x => questionObjects.Any(y => y.Split(':')[0] == x.Split(':')[0]) && !questionObjects.Contains(x)))
                        continue;
                    var objectScope = objects.Count == 0 ? questionScope
                        : string.Join("|", questionObjects.Concat(objects).Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                    if (requireExplicitScope && ownProducts.Count == 0 && objectScope.Length == 0) continue;
                    var owners = ownProducts.Count == 0 ? new List<string> { "" } : ownProducts;
                    var qualifier = string.Join("|", FactQualifiers.Where(x => clause.Contains(x))
                        .OrderBy(x => x, StringComparer.Ordinal));
                    var clean = Regex.Replace(clause,
                        @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}", "");
                    clean = NamedObjectLabel.Replace(clean, "").Trim();
                    Action<string, string> add = (kind, value) =>
                    {
                        foreach (var owner in owners)
                        {
                            var key = owner + "\u001f" + objectScope + "\u001f" + qualifier + "\u001f" + kind;
                            HashSet<string> values;
                            if (!result.TryGetValue(key, out values))
                                result[key] = values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            values.Add(value);
                            if (observe != null) observe(key, value, clause);
                        }
                    };
                    var directions = ProductAssertionPolarities(clean).Distinct().ToList();
                    var features = CapabilityFeatures(clean);
                    if (directions.Count == 1 && features.Count == 1)
                        add("capability:" + features[0], directions[0].ToString());
                    var state = KnowledgeEngineV2Semantics.Compact(NormalizeDerivedConclusion(clean));
                    var stateMatch = Regex.Match(state, @"^(?<subject>会员|账号|账户|订单|服务|设备|商品|付款|支付)(?<state>已|未)(?<action>开通|激活|绑定|登录|付款|支付|取消|关闭|发货|到账|退款|完成|生效)$");
                    if (stateMatch.Success)
                        add("state:" + stateMatch.Groups["subject"].Value + ":" + stateMatch.Groups["action"].Value,
                            stateMatch.Groups["state"].Value);
                    // Exact amounts only. Different business categories, units
                    // and bounds are not interchangeable.
                    foreach (Match number in ConcreteNumberRegex.Matches(clean))
                    {
                        if (NumericRelation(clean, number) != "exact" || !NumericAssertionAffirmative(clean, number)) continue;
                        var value = NormalizeNumericClaim(number.Value);
                        var unit = Regex.Replace(value, @"^[+\-−]?\d+(?:\.\d+)?", "");
                        if (unit == value) continue;
                        var kind = NumericKindAt(clean, number);
                        if (kind == "quantity" && !Regex.IsMatch(clean, @"数量|件数|购买数量|库存")) continue;
                        add("numeric:" + kind + ":" + unit, value);
                    }
                }
            }
            return result;
        }

        // Narrow operator correction: change only the typed fact token, not
        // arbitrary wording, predicates, units, product ownership or conditions.
        internal static string RewriteAtomicFactValue(KnowledgeV2AtomicFactRow atom, string newValue)
        {
            if (atom == null || string.IsNullOrWhiteSpace(newValue)) return null;
            newValue = newValue.Trim();
            var clause = atom.EvidenceClause ?? "";
            var kind = (atom.FactKey ?? "").Split('\u001f').Last();
            if (kind.StartsWith("numeric:", StringComparison.Ordinal))
            {
                var value = ConcreteNumberRegex.Match(newValue);
                if (!value.Success || value.Index != 0 || value.Length != newValue.Length) return null;
                var normalized = NormalizeNumericClaim(newValue);
                if (normalized == atom.FactValue
                    || Regex.Replace(normalized, @"^[+\-−]?\d+(?:\.\d+)?", "")
                        != Regex.Replace(atom.FactValue, @"^[+\-−]?\d+(?:\.\d+)?", "")) return null;
                var matches = ConcreteNumberRegex.Matches(clause).Cast<Match>().Where(m =>
                    NormalizeNumericClaim(m.Value) == atom.FactValue
                    && NumericRelation(clause, m) == "exact"
                    && NumericAssertionAffirmative(clause, m)).ToList();
                if (matches.Count != 1) return null;
                return clause.Substring(0, matches[0].Index) + newValue
                    + clause.Substring(matches[0].Index + matches[0].Length);
            }
            if (kind.StartsWith("state:", StringComparison.Ordinal))
            {
                if ((newValue != "已" && newValue != "未") || newValue == atom.FactValue) return null;
                var matches = Regex.Matches(clause, atom.FactValue == "已" ? @"已经|已" : @"尚未|未");
                if (matches.Count != 1) return null;
                var m = matches[0];
                return clause.Substring(0, m.Index) + newValue + clause.Substring(m.Index + m.Length);
            }
            if (kind.StartsWith("capability:", StringComparison.Ordinal))
            {
                if ((newValue != "1" && newValue != "-1") || newValue == atom.FactValue) return null;
                var matches = Regex.Matches(clause, @"不支持|支持");
                if (matches.Count != 1 || (matches[0].Value == "支持" ? "1" : "-1") != atom.FactValue) return null;
                var m = matches[0];
                return clause.Substring(0, m.Index) + (newValue == "1" ? "支持" : "不支持")
                    + clause.Substring(m.Index + m.Length);
            }
            return null;
        }

        private static string OppositeStateClaim(string claim)
        {
            var value = KnowledgeEngineV2Semantics.Compact(NormalizeDerivedConclusion(claim));
            var match = Regex.Match(value, @"^(?<subject>会员|账号|账户|订单|服务|设备|商品|付款|支付)(?<state>已|未)(?<action>开通|激活|绑定|登录|付款|支付|取消|关闭|发货|到账|退款|完成|生效)$");
            if (!match.Success) return null;
            return match.Groups["subject"].Value + (match.Groups["state"].Value == "已" ? "未" : "已")
                + match.Groups["action"].Value;
        }

        // Causation is an additional assertion, not the conjunction of two
        // true facts. Require an explicitly stated directed relation from one
        // approved record. Never synthesize an edge across separate records.
        private static readonly Regex ExplicitCausalLink = new Regex(
            @"因为|由于|所以|因此|因而|故而|从而|进而|以致|导致|造成|使得|源于|归因于|引起|促成|缘于|因[^。；;！？!?]{1,60}而|原因(?:在于|是)|由此可见|这说明|这意味着|意味着|证明|既然|才会|才可以|只要|仅当|如果|假如|除非|于是|可见|足以证明|可以判断",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string CanonicalCausalSentence(string value)
        {
            // Normalize only presentation, not direction, negation or numbers.
            return Regex.Replace((value ?? "").Replace("已经", "已").Replace("尚未", "未"),
                @"[\s，。；;！!]+|(?<!\d),|,(?!\d)", "");
        }

        // Parse only explicit forward, asserted edges. Other causal grammar
        // remains exact-sentence-only; do not infer transitivity or direction.
        private static List<Tuple<string,string>> ExplicitForwardCausalEdges(string sentence)
        {
            var text = sentence ?? "";
            if (text.Length > 600 || NonAssertiveConclusion.IsMatch(text)
                || Regex.IsMatch(text, @"可能|也许|或许|听说|据说|不确定|不代表|不意味着|并非|不是因为|无法确认|不能确认|没有证据|[“”「」『』]"))
                return null;
            var nodes = Regex.Split(text, @"(?:因此|所以|因而|故而|从而|进而|导致|造成|使得)")
                .Select(x => x.Trim(' ', '，', ',', '：', ':')).ToList();
            if (nodes.Count < 2 || nodes.Count > 7 || nodes.Any(x => x.Length == 0
                || ExplicitCausalLink.IsMatch(x) || NonAssertiveConclusion.IsMatch(x)
                || Regex.IsMatch(x, @"[，,；;]|并且|而且|同时|以及|但是|然而|不过")
                || (!DerivedStateClaim.IsMatch(x) && !StandaloneBusinessStateClaim.IsMatch(x))))
                return null;
            var canonical = nodes.Select(CanonicalCausalSentence).ToList();
            if (canonical.Distinct(StringComparer.OrdinalIgnoreCase).Count() != canonical.Count) return null;
            return canonical.Zip(canonical.Skip(1), (from,to) => Tuple.Create(from,to)).ToList();
        }

        private static bool SameExplicitCausalChain(string claim, string source)
        {
            var left = ExplicitForwardCausalEdges(claim);
            var right = ExplicitForwardCausalEdges(source);
            return left != null && right != null && left.SequenceEqual(right);
        }

        private static bool HasDirectCausalEvidence(string sentence, string question,
            List<ApprovedFact> approved, List<string> requestedProducts)
        {
            var claimProducts = ExplicitProducts(sentence);
            if (claimProducts.Any(x => !requestedProducts.Contains(x, StringComparer.OrdinalIgnoreCase)))
                return false;
            var scope = claimProducts.Count > 0 ? claimProducts : requestedProducts;
            // A multi-product causal claim requires an explicit relationship
            // between those objects; an unqualified collective is not a proof.
            if (scope.Count > 1 && claimProducts.Count != scope.Count) return false;
            var canonical = CanonicalCausalSentence(sentence);
            if (canonical.Length == 0 || Regex.IsMatch(sentence,
                @"^(?:所以|因此|从而|因而|于是|由此可见|可见|这说明|这意味着)")) return false;
            foreach (var fact in approved)
            {
                if (scope.Count == 0 ? fact.Products.Count != 0
                    : scope.Any(id => !fact.Products.Contains(id, StringComparer.OrdinalIgnoreCase))) continue;
                foreach (Match candidate in Regex.Matches(fact.Answer ?? "", @"[^。；;！？!?\r\n]+[！？!?]?"))
                {
                    var source = candidate.Value.Trim();
                    if (!ExplicitCausalLink.IsMatch(source) || NonAssertiveConclusion.IsMatch(source)
                        || Regex.IsMatch(source, @"可能|也许|或许|听说|据说|不确定|不代表|不意味着|并非|不是因为|无法确认|不能确认|没有证据|[“”「」『』]")) continue;
                    if (!string.Equals(canonical, CanonicalCausalSentence(source), StringComparison.OrdinalIgnoreCase)
                        && !SameExplicitCausalChain(sentence, source)) continue;
                    if (scope.Count > 0 && scope.Any(id => !ClauseOwnsProduct(fact, source, id))) continue;
                    if (!NamedObjectScopeCompatible(sentence, source, question,
                        NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)) continue;
                    if (!ConflictQualifiersCompatible(sentence, source, fact.Conditions, question)) continue;
                    return true;
                }
            }
            return false;
        }

        internal static bool HasUnverifiedDerivedConclusions(
            string question, string answer, string approvedV2ContextEvidence, string authoritativeEvidence)
        {
            if (string.IsNullOrWhiteSpace(answer)) return false;
            var approved = ApprovedFacts(approvedV2ContextEvidence);
            var requestedProducts = RequestedProducts(question, approvedV2ContextEvidence);
            // Keep comma-separated premise and outcome together. The older
            // per-clause check remains for non-causal independent assertions.
            var independent = new List<string>();
            foreach (Match match in Regex.Matches(answer, @"[^。；;！？!?\r\n]+[！？!?]?"))
            {
                var sentence = match.Value.Trim();
                if (ExplicitCausalLink.IsMatch(sentence))
                {
                    // A clarification can contain a causal question, but it
                    // cannot exempt a separate assertion joined by punctuation.
                    if (NonAssertiveConclusion.IsMatch(sentence)
                        && !Regex.IsMatch(sentence, @"[，,：:]|但|不过|然而|并且|同时|且")) continue;
                    if (!HasDirectCausalEvidence(sentence, question, approved, requestedProducts)) return true;
                    // An exact approved chain is not sufficient if an applicable
                    // record explicitly contradicts one of its intermediate states.
                    foreach (var segment in FactClauses(sentence).SelectMany(ExtractConclusionClauses))
                    {
                        if (HasContradictoryScopedEvidence(question, segment, approvedV2ContextEvidence))
                            return true;
                    }
                    continue;
                }
                independent.Add(sentence);
            }
            foreach (var raw in independent.SelectMany(FactAssertionClauses))
            {
                var clause = raw.Trim();
                if (clause.Length == 0
                    || (!DerivedStateClaim.IsMatch(clause) && !StandaloneBusinessStateClaim.IsMatch(clause))) continue;
                if (IsNonAssertiveFactClause(clause)) continue;

                var conclusions = ExtractConclusionClauses(clause);
                foreach (var conclusion in conclusions)
                {
                    var claim = NormalizeDerivedConclusion(conclusion);
                    if (claim.Length < 2
                        || (!DerivedStateClaim.IsMatch(claim) && !StandaloneBusinessStateClaim.IsMatch(claim))) continue;
                    // Normalization removes product labels from the business text.
                    // Read ownership from the original fragment before that step.
                    var explicitlyClaimedProducts = ExplicitProducts(conclusion);
                    if (explicitlyClaimedProducts.Any(id => !requestedProducts.Contains(id, StringComparer.OrdinalIgnoreCase)))
                        return true;
                    if (explicitlyClaimedProducts.Count > 1 && !HasCollectiveScope(conclusion))
                        return true;
                    var productIds = explicitlyClaimedProducts.Count > 0
                        ? explicitlyClaimedProducts : requestedProducts;
                    if (productIds.Count > 1)
                    {
                        // Even a collective word such as "都" must be backed by
                        // an independent fact for every requested product.
                        if (!productIds.All(id => HasDirectConclusionEvidence(
                            claim, id, question, approved, authoritativeEvidence, answer)))
                            return true;
                    }
                    else if (productIds.Count == 1)
                    {
                        if (!HasDirectConclusionEvidence(
                            claim, productIds[0], question, approved, authoritativeEvidence, answer))
                            return true;
                    }
                    else if (!HasDirectConclusionEvidence(
                        claim, null, question, approved, authoritativeEvidence, answer))
                        return true;
                }
            }
            return false;
        }

        private static List<string> ExtractConclusionClauses(string clause)
        {
            var result = new List<string>();
            var source = clause ?? string.Empty;
            var matches = InferenceConnector.Matches(source);
            var candidates = new List<string>();
            if (matches.Count == 0)
            {
                var whole = NormalizeInferenceFragment(source);
                if (whole.Length > 0) candidates.Add(whole);
            }
            else
            {
                // Validate every assertion on both sides of a causal connector.
                // Checking only the tail is unsafe: "会员已开通因为付款成功"
                // could otherwise borrow the supported payment premise and skip
                // the unsupported membership outcome.
                var cursor = 0;
                foreach (Match match in matches)
                {
                    var segment = NormalizeInferenceFragment(
                        source.Substring(cursor, match.Index - cursor));
                    if (segment.Length > 0) candidates.Add(segment);
                    cursor = match.Index + match.Length;
                }
                var tail = NormalizeInferenceFragment(source.Substring(cursor));
                if (tail.Length > 0) candidates.Add(tail);
            }

            // A single natural sentence can assert several independent facts.
            // Validate each premise, result and conjunction separately so one
            // approved fact can never authorize a different business conclusion.
            foreach (var candidate in candidates)
            foreach (var part in Regex.Split(candidate, @"(?:并且|而且|以及|同时|且)"))
            {
                var value = NormalizeInferenceFragment(part);
                if (value.Length > 0) result.Add(value);
            }
            return result.Distinct(StringComparer.Ordinal).ToList();
        }

        private static string NormalizeInferenceFragment(string value)
        {
            var text = (value ?? string.Empty).Trim()
                .Trim('，', ',', '。', '；', ';', '：', ':', ' ');
            // Remove connective residue around clauses such as
            // "会员已开通的原因是付款成功".
            text = Regex.Replace(text, @"(?:的原因(?:在于)?|原因(?:在于|是)|是|的)$", string.Empty);
            return text.Trim().Trim('，', ',', '。', '；', ';', '：', ':', ' ');
        }

        private static string NormalizeDerivedConclusion(string value)
        {
            var text = (value ?? string.Empty).Trim();
            // Product labels select evidence ownership; they are not part of
            // the business conclusion that must match the approved answer clause.
            text = Regex.Replace(text,
                @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}",
                string.Empty);
            text = Regex.Replace(text,
                @"^(?:那么|因此|所以|则|就|由此可见|这说明|这意味着|也就是说|可见|说明|意味着|代表|证明|既然如此)+",
                string.Empty, RegexOptions.IgnoreCase).Trim();
            text = text.Replace("已经", "已").Replace("尚未", "未")
                .Replace("就已", "已").Replace("就未", "未");
            text = Regex.Replace(text, @"^(?:(?:所有|全部|各个)(?:商品|产品)?|都|均|各自|和|与|以及|并且|及)+", string.Empty);
            text = Regex.Replace(text, @"^(?:其实|实际上|显然|肯定|一定|应该|必然)+", string.Empty);
            text = Regex.Replace(text, @"(?:了|啦|呢|哦|呀|吧|的)$", string.Empty);
            return text;
        }

        // Semantic paraphrase is a whitelist, not a similarity escape hatch:
        // capability, account prerequisites, payment channels, inventory state,
        // and ordered procedures each have their own typed proof. Numeric, live
        // transaction, refund, and other unsupported predicates remain exact/strict.
        private static bool HasSemanticConclusionEvidence(
            string claim, string candidate, ApprovedFact fact, string question,
            string scopeClaim = null)
        {
            if (fact == null || string.IsNullOrWhiteSpace(candidate)) return false;
            var claimQuery = KnowledgeEngineV2Semantics.Parse(claim, null);
            var claimPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                claimQuery == null ? string.Empty : claimQuery.Predicate);
            var questionQuery = KnowledgeEngineV2Semantics.Parse(question, null);
            var questionPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                questionQuery == null ? string.Empty : questionQuery.Predicate);
            // The answer clause may be a natural-language assertion rather than a
            // question-shaped phrase (e.g. "目前有现货" or "可以使用微信付款").
            // Use the buyer's explicit predicate only when the clause itself is
            // untyped; semantic tokens below must still independently match.
            if (claimPredicate == "general" && questionPredicate != "general")
                claimPredicate = questionPredicate;
            var factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(fact.Predicate);
            if (factPredicate == "general")
            {
                var factQuery = KnowledgeEngineV2Semantics.Parse(fact.Question, null);
                factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                    factQuery == null ? string.Empty : factQuery.Predicate);
            }
            var claimIsPrerequisite = claimPredicate == "account_binding"
                || claimPredicate == "requirements" || claimPredicate == "activation_method"
                || claimPredicate == "procedure";
            var factIsPrerequisite = factPredicate == "account_binding"
                || factPredicate == "requirements" || factPredicate == "activation_method"
                || factPredicate == "procedure";
            if (claimPredicate == "general" || factPredicate == "general"
                || (!string.Equals(claimPredicate, factPredicate, StringComparison.OrdinalIgnoreCase)
                    && !(claimIsPrerequisite && factIsPrerequisite)))
                return false;

            var objectScopeClaim = string.IsNullOrWhiteSpace(scopeClaim) ? claim : scopeClaim;
            if (!NamedObjectScopeCompatible(objectScopeClaim, candidate, question,
                NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)
                || !QualifiersCompatible(claim, candidate + "；" + fact.Conditions, question))
                return false;

            var requestedEntities = KnowledgeEngineV2Semantics.ExtractEntities(claim)
                .Where(x => !KnowledgeEngineV2Semantics.IsProductEntity(x))
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var declaredEntities = (fact.Entities ?? new List<string>())
                .Concat(KnowledgeEngineV2Semantics.ExtractEntities(
                    (fact.Subject ?? string.Empty) + " " + fact.Question + " " + candidate + " "
                    + string.Join(" ", fact.Aliases ?? new List<string>())))
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (requestedEntities.Any(requested => !declaredEntities.Any(declared =>
                declared.IndexOf(requested, StringComparison.OrdinalIgnoreCase) >= 0
                || requested.IndexOf(declared, StringComparison.OrdinalIgnoreCase) >= 0)))
                return false;

            if (claimPredicate == "device_support" || claimPredicate == "feature_support"
                || claimPredicate == "product_variant" || claimPredicate == "membership_type")
            {
                var claimIntent = KnowledgeEngineV2Semantics.NormalizeIntent(
                    claimQuery == null ? string.Empty : claimQuery.Intent);
                var factIntent = KnowledgeEngineV2Semantics.NormalizeIntent(fact.Intent);
                if (claimIntent != "general" && factIntent != "general"
                    && !string.Equals(claimIntent, factIntent, StringComparison.OrdinalIgnoreCase))
                    return false;
                var requestedDirections = ProductAssertionPolarities(claim).Distinct().ToList();
                var evidenceDirection = CapabilityEvidencePolarity(candidate, factPredicate);
                if (requestedDirections.Count != 1 || evidenceDirection == 0
                    || requestedDirections[0] != evidenceDirection) return false;
                var features = CapabilityFeatures(claim);
                return CapabilityFeaturesMatch(features, candidate, fact.Question);
            }

            if (claimPredicate == "payment_method")
                return HasMatchingPaymentMethodEvidence(claim, candidate);

            if (claimPredicate == "inventory_status")
                return HasMatchingInventoryEvidence(claim, candidate);

            if (claimPredicate == "account_binding" || claimPredicate == "requirements"
                || claimPredicate == "activation_method" || claimPredicate == "procedure")
            {
                var requestedAccountActions = AccountAccessActions(claim);
                if (requestedAccountActions.Count > 0)
                {
                    var evidenceActions = AccountAccessActions(candidate);
                    if (evidenceActions.Count == 0 || !HasPositiveAccountAccessEvidence(candidate))
                        return false;
                    var isAlternative = Regex.IsMatch(claim, @"或|或者");
                    var accountMatched = isAlternative
                        ? requestedAccountActions.Intersect(evidenceActions, StringComparer.OrdinalIgnoreCase).Any()
                        : requestedAccountActions.All(x => evidenceActions.Contains(x, StringComparer.OrdinalIgnoreCase));
                    if (!accountMatched) return false;
                    // Do not let a supported login prerequisite authorize a second,
                    // unrelated step in the same clause (for example "login then view
                    // the membership status"). Every additional action must also exist
                    // in the approved evidence and retain its order.
                    var accountActionSet = new HashSet<string>(
                        new[] { "login", "bind", "authorize", "install_update", "enable", "connect" },
                        StringComparer.OrdinalIgnoreCase);
                    var allRequestedActions = ProcedureActions(claim);
                    var allEvidenceActions = ProcedureActions(candidate);
                    var otherRequestedActions = allRequestedActions
                        .Where(x => !accountActionSet.Contains(x)).ToList();
                    var otherEvidenceActions = allEvidenceActions
                        .Where(x => !accountActionSet.Contains(x)).ToList();
                    return otherRequestedActions.Count == 0
                        || IsOrderedSubsequence(otherRequestedActions, otherEvidenceActions);
                }
                return HasMatchingProcedureEvidence(claim, candidate);
            }

            if (claimPredicate == "purchase_channel" || claimPredicate == "customer_service_contact"
                || claimPredicate == "validity_period" || claimPredicate == "price_validity")
                return HasMatchingProcedureEvidence(claim, candidate);

            return false;
        }

        private static int CapabilityEvidencePolarity(string text, string predicate)
        {
            var directions = ProductAssertionPolarities(text).Distinct().ToList();
            if (directions.Count == 1) return directions[0];
            if (directions.Count > 1) return 0;
            if (predicate != "device_support" && predicate != "feature_support"
                && predicate != "product_variant" && predicate != "membership_type") return 0;
            var compact = KnowledgeEngineV2Semantics.Compact(text);
            if (Regex.IsMatch(compact, @"^(?:亲|您好|嗯|是的|当然)?(?:可以|可以的|没问题|支持使用)$"))
                return 1;
            if (Regex.IsMatch(compact, @"^(?:亲|您好|嗯)?(?:不可以|不支持|不能|无法|不兼容)$"))
                return -1;
            return 0;
        }

        private static List<string> AccountAccessActions(string text)
        {
            var actions = new List<string>();
            if (Regex.IsMatch(text ?? string.Empty, @"登录|登陆")) actions.Add("login");
            if (Regex.IsMatch(text ?? string.Empty, @"绑定")) actions.Add("bind");
            if (Regex.IsMatch(text ?? string.Empty, @"授权")) actions.Add("authorize");
            if (Regex.IsMatch(text ?? string.Empty, @"安装|下载|升级|更新")) actions.Add("install_or_update");
            if (Regex.IsMatch(text ?? string.Empty, @"开启|打开|启用")) actions.Add("enable");
            if (Regex.IsMatch(text ?? string.Empty, @"连接|联网|网络")) actions.Add("connect");
            return actions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool HasPositiveAccountAccessEvidence(string text)
        {
            if (Regex.IsMatch(text ?? string.Empty,
                @"(?:不支持|不能|无法|不可|禁止).{0,12}(?:登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网)"
                + @"|(?:登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网).{0,12}(?:不支持|不能|无法|不可|禁止)"))
                return false;
            return Regex.IsMatch(text ?? string.Empty,
                @"(?:能|可以|可|支持|需|需要|必须|先|选择|安装|开启|启用|连接|登录|绑定).{0,18}(?:登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网|账号|权限)"
                + @"|(?:登录|登陆|绑定|授权).{0,18}(?:账号|本人|自己|酷狗|应用|软件)");
        }

        private static List<string> ExtractPaymentChannels(string text)
        {
            var channels = new List<string>();
            text = text ?? string.Empty;
            if (Regex.IsMatch(text, @"微信|WeChat", RegexOptions.IgnoreCase)) channels.Add("wechat");
            if (Regex.IsMatch(text, @"支付宝|Alipay", RegexOptions.IgnoreCase)) channels.Add("alipay");
            if (Regex.IsMatch(text, @"云闪付|银联", RegexOptions.IgnoreCase)) channels.Add("unionpay");
            if (Regex.IsMatch(text, @"银行卡", RegexOptions.IgnoreCase)) channels.Add("bank_card");
            if (Regex.IsMatch(text, @"信用卡", RegexOptions.IgnoreCase)) channels.Add("credit_card");
            if (Regex.IsMatch(text, @"花呗", RegexOptions.IgnoreCase)) channels.Add("huabei");
            if (Regex.IsMatch(text, @"PayPal", RegexOptions.IgnoreCase)) channels.Add("paypal");
            return channels.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool HasMatchingPaymentMethodEvidence(string claim, string candidate)
        {
            var requested = ExtractPaymentChannels(claim);
            var supported = ExtractPaymentChannels(candidate);
            if (requested.Count == 0 || supported.Count == 0) return false;
            var claimPolarity = DetectPolarity(claim);
            var evidencePolarity = DetectPolarity(candidate);
            if (claimPolarity == 0 || evidencePolarity == 0 || claimPolarity != evidencePolarity)
                return false;
            return Regex.IsMatch(claim ?? string.Empty, @"或|或者")
                ? requested.Intersect(supported, StringComparer.OrdinalIgnoreCase).Any()
                : requested.All(x => supported.Contains(x, StringComparer.OrdinalIgnoreCase));
        }

        private static int InventoryEvidencePolarity(string text)
        {
            text = text ?? string.Empty;
            var negative = Regex.IsMatch(text,
                @"无货|没货|缺货|售罄|库存不足|没有库存|暂无库存|暂时无货");
            var positive = Regex.IsMatch(text,
                @"有货|现货|库存充足|有库存");
            if (negative == positive) return 0;
            return negative ? -1 : 1;
        }

        private static bool HasMatchingInventoryEvidence(string claim, string candidate)
        {
            var claimState = InventoryEvidencePolarity(claim);
            var evidenceState = InventoryEvidencePolarity(candidate);
            return claimState != 0 && claimState == evidenceState;
        }

        private static List<string> ProcedureActions(string text)
        {
            text = text ?? string.Empty;
            var matches = new List<Tuple<int, string>>();
            var patterns = new[]
            {
                Tuple.Create("order", @"购买|下单|拍下|提交订单"),
                Tuple.Create("pay", @"付款|支付"),
                Tuple.Create("view", @"查看|查询"),
                Tuple.Create("get", @"获取|领取|收到"),
                Tuple.Create("redeem", @"兑换"),
                Tuple.Create("activate", @"激活|开通"),
                Tuple.Create("apply", @"申请|提交(?!订单)"),
                Tuple.Create("select", @"选择|选取"),
                Tuple.Create("topup", @"充值"),
                Tuple.Create("contact", @"(?:联系|咨询|找).{0,4}(?:客服|卖家|商家)|(?:客服|卖家|商家).{0,4}(?:联系|咨询)"),
                Tuple.Create("login", @"登录|登陆"),
                Tuple.Create("bind", @"绑定"),
                Tuple.Create("authorize", @"授权"),
                Tuple.Create("install_update", @"安装|下载|升级|更新"),
                Tuple.Create("enable", @"开启|启用"),
                Tuple.Create("connect", @"连接|联网")
            };
            foreach (var pattern in patterns)
            foreach (Match match in Regex.Matches(text, pattern.Item2, RegexOptions.IgnoreCase))
                matches.Add(Tuple.Create(match.Index, pattern.Item1));
            return matches.OrderBy(x => x.Item1)
                .Select(x => x.Item2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool HasNegativeProcedureAction(string text)
        {
            return Regex.IsMatch(text ?? string.Empty,
                @"(?:不支持|不需要|无需|不用|免登录|不能|无法|不可|禁止|未能|尚未|没有).{0,12}"
                + @"(?:购买|下单|拍下|付款|支付|查看|查询|获取|领取|收到|兑换|激活|开通|申请|提交|选择|充值|联系|咨询|找|登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网)"
                + @"|(?:购买|下单|拍下|付款|支付|查看|查询|获取|领取|收到|兑换|激活|开通|申请|提交|选择|充值|联系|咨询|登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网).{0,12}"
                + @"(?:不支持|不能|无法|不可|禁止|未能|尚未|没有)",
                RegexOptions.IgnoreCase);
        }

        private static bool IsOrderedSubsequence(List<string> requested, List<string> supported)
        {
            if (requested == null || requested.Count == 0 || supported == null || supported.Count == 0)
                return false;
            var index = 0;
            for (var i = 0; i < supported.Count && index < requested.Count; i++)
                if (string.Equals(requested[index], supported[i], StringComparison.OrdinalIgnoreCase))
                    index++;
            return index == requested.Count;
        }

        private static bool HasMatchingProcedureEvidence(string claim, string candidate)
        {
            if (HasNegativeProcedureAction(candidate)) return false;
            var requested = ProcedureActions(claim);
            var supported = ProcedureActions(candidate);
            if (requested.Count == 0 || supported.Count == 0) return false;
            if (Regex.IsMatch(claim ?? string.Empty, @"或|或者"))
                return requested.Intersect(supported, StringComparer.OrdinalIgnoreCase).Any();
            // Ordered steps matter: evidence for "pay then view" cannot authorize
            // a different workflow such as "view then pay" or "pay then activate".
            return IsOrderedSubsequence(requested, supported);
        }

        private static bool IsExplicitPrerequisiteClause(string clause)
        {
            return Regex.IsMatch(clause ?? string.Empty,
                @"(?:需|需要|必须|前提(?:是|为)?|条件(?:是|为)?|只有|仅当|如果|若|当).{0,48}"
                + @"(?:登录|登陆|绑定|授权|安装|下载|升级|更新|开启|启用|连接|联网|网络|版本|账号|权限|客户端|应用|软件)");
        }

        private static string GetNarrowerScopeQualifier(string evidenceText, string requestedText)
        {
            var evidence = KnowledgeEngineV2Semantics.Compact(evidenceText);
            var requested = KnowledgeEngineV2Semantics.Compact(requestedText);
            var qualifiers = new[]
            {
                "自带", "内置", "预装", "第三方", "外接", "投屏", "网页版", "桌面版",
                "移动端", "电视端", "手机端", "安卓端", "Android", "iOS", "Windows",
                "macOS", "会员版", "家庭版", "标准版", "专业版", "旗舰版", "试用版"
            };
            return qualifiers.FirstOrDefault(term =>
            {
                var normalized = KnowledgeEngineV2Semantics.Compact(term);
                return evidence.Contains(normalized) && !requested.Contains(normalized);
            }) ?? string.Empty;
        }

        private static bool HasNarrowerScopeQualifier(string evidenceText, string requestedText)
        {
            return !string.IsNullOrWhiteSpace(GetNarrowerScopeQualifier(evidenceText, requestedText));
        }

        private static bool IsPrerequisiteCompatibleWithNarrowScope(
            string qualifier, List<string> prerequisites)
        {
            var text = string.Join(" ", prerequisites ?? new List<string>());
            var normalized = KnowledgeEngineV2Semantics.Compact(qualifier);
            if (new[] { "自带", "内置", "预装", "第三方", "外接", "网页版", "桌面版" }
                .Any(x => normalized == KnowledgeEngineV2Semantics.Compact(x)))
                return Regex.IsMatch(text, @"登录|登陆|绑定|授权|安装|下载|开启|启用|连接");
            if (new[] { "会员版", "家庭版", "标准版", "专业版", "旗舰版", "试用版" }
                .Any(x => normalized == KnowledgeEngineV2Semantics.Compact(x)))
                return Regex.IsMatch(text, @"会员|权益|套餐|订阅|开通|付费|购买");
            if (new[] { "投屏", "移动端", "电视端", "手机端", "安卓端", "Android", "iOS", "Windows", "macOS" }
                .Any(x => normalized == KnowledgeEngineV2Semantics.Compact(x)))
                return Regex.IsMatch(text, @"版本|安装|下载|升级|更新|开启|启用|连接|联网|网络");
            return false;
        }

        private static List<string> FactEntityKeys(ApprovedFact fact)
        {
            if (fact == null) return new List<string>();
            return (fact.Entities ?? new List<string>())
                .Concat(KnowledgeEngineV2Semantics.ExtractEntities(
                    (fact.Subject ?? string.Empty) + " " + fact.Question + " " + fact.Answer + " "
                    + string.Join(" ", fact.Aliases ?? new List<string>())))
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool HasRelatedPrerequisiteEvidence(
            List<string> prerequisites, ApprovedFact conflictingFact,
            List<ApprovedFact> approved, string question)
        {
            var conflictingEntities = FactEntityKeys(conflictingFact);
            if (conflictingEntities.Count == 0) return false;
            foreach (var prerequisite in prerequisites ?? new List<string>())
            {
                var prerequisiteQuery = KnowledgeEngineV2Semantics.Parse(prerequisite, null);
                var prerequisitePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                    prerequisiteQuery == null ? string.Empty : prerequisiteQuery.Predicate);
                if (prerequisitePredicate == "general") continue;
                foreach (var fact in approved ?? new List<ApprovedFact>())
                {
                    var factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(fact.Predicate);
                    if (factPredicate == "general")
                    {
                        var factQuery = KnowledgeEngineV2Semantics.Parse(fact.Question, null);
                        factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                            factQuery == null ? string.Empty : factQuery.Predicate);
                    }
                    var prerequisitePredicateFamily = prerequisitePredicate == "account_binding"
                        || prerequisitePredicate == "requirements" || prerequisitePredicate == "activation_method"
                        || prerequisitePredicate == "procedure";
                    var factPredicateFamily = factPredicate == "account_binding"
                        || factPredicate == "requirements" || factPredicate == "activation_method"
                        || factPredicate == "procedure";
                    if (!string.Equals(factPredicate, prerequisitePredicate, StringComparison.OrdinalIgnoreCase)
                        && !(prerequisitePredicateFamily && factPredicateFamily))
                        continue;
                    if (conflictingFact.Products.Count == 0 && fact.Products.Count > 0) continue;
                    if (conflictingFact.Products.Count > 0 && fact.Products.Count > 0
                        && !conflictingFact.Products.Any(id => fact.Products.Contains(id, StringComparer.OrdinalIgnoreCase)))
                        continue;
                    if (!ConclusionEvidenceClauses(fact.Answer).Any(candidate =>
                        HasSemanticConclusionEvidence(prerequisite, candidate, fact, question)))
                        continue;
                    var prerequisiteEntities = FactEntityKeys(fact);
                    var shared = conflictingEntities.Where(left => prerequisiteEntities.Any(right =>
                        right.IndexOf(left, StringComparison.OrdinalIgnoreCase) >= 0
                        || left.IndexOf(right, StringComparison.OrdinalIgnoreCase) >= 0))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    // A prerequisite must concern the same device/application/account
                    // scope as the narrower negative fact, not merely share a generic
                    // word such as "support" or "use".
                    if (shared.Count >= 2) return true;
                }
            }
            return false;
        }

        internal static bool HasConditionallyQualifiedCapabilityAnswer(
            string question, string answer, string evidence)
        {
            if (string.IsNullOrWhiteSpace(answer) || string.IsNullOrWhiteSpace(evidence)) return false;
            var query = KnowledgeEngineV2Semantics.Parse(question, null);
            var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                query == null ? string.Empty : query.Predicate);
            if (queryPredicate != "device_support" && queryPredicate != "feature_support"
                && queryPredicate != "product_variant" && queryPredicate != "membership_type")
                return false;

            var facts = ApprovedFacts(evidence);
            if (facts.Count == 0) return false;
            var requestedProducts = RequestedProducts(question, evidence);
            var positiveClaims = FactClauses(answer)
                .Where(clause => ProductAssertionPolarities(clause).Distinct().Count() == 1
                    && ProductAssertionPolarities(clause).FirstOrDefault() > 0)
                .ToList();
            var prerequisites = FactClauses(answer).Where(IsExplicitPrerequisiteClause).ToList();
            if (positiveClaims.Count == 0 || prerequisites.Count == 0) return false;

            foreach (var claim in positiveClaims)
            {
                var ids = ExplicitProducts(claim);
                if (ids.Count == 0) ids = requestedProducts;
                if (ids.Count > 1)
                {
                    if (!ids.All(id => HasDirectConclusionEvidence(claim, id, question, facts, string.Empty, answer)))
                        return false;
                }
                else if (!HasDirectConclusionEvidence(
                    claim, ids.Count == 1 ? ids[0] : null, question, facts, string.Empty, answer))
                    return false;
            }

            foreach (var prerequisite in prerequisites)
            {
                var ids = ExplicitProducts(prerequisite);
                if (ids.Count == 0) ids = requestedProducts;
                if (ids.Count > 1)
                {
                    if (!ids.All(id => HasDirectConclusionEvidence(prerequisite, id, question, facts, string.Empty, answer)))
                        return false;
                }
                else if (!HasDirectConclusionEvidence(
                    prerequisite, ids.Count == 1 ? ids[0] : null, question, facts, string.Empty, answer))
                    return false;
            }

            var hasNarrowConflict = false;
            foreach (var fact in facts)
            {
                var factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(fact.Predicate);
                if (factPredicate == "general")
                {
                    var factQuery = KnowledgeEngineV2Semantics.Parse(fact.Question, null);
                    factPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                        factQuery == null ? string.Empty : factQuery.Predicate);
                }
                if (!string.Equals(factPredicate, queryPredicate, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (requestedProducts.Count == 0 && fact.Products.Count > 0) continue;
                if (requestedProducts.Count > 0 && fact.Products.Count > 0
                    && !fact.Products.Any(id => requestedProducts.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    continue;

                foreach (var candidate in ConclusionEvidenceClauses(fact.Answer))
                {
                    if (CapabilityEvidencePolarity(candidate, factPredicate) >= 0) continue;
                    var applicablePositiveClaim = positiveClaims.FirstOrDefault(claim =>
                    {
                        var features = CapabilityFeatures(claim);
                        return NamedObjectScopeCompatible(answer, candidate, question,
                                NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)
                            && (features.Count == 0 || CapabilityFeaturesMatch(features, candidate, fact.Question));
                    });
                    if (applicablePositiveClaim == null) continue;
                    var narrowQualifier = GetNarrowerScopeQualifier(
                        fact.Answer + " " + fact.Conditions, question + " " + answer);
                    if (string.IsNullOrWhiteSpace(narrowQualifier)
                        || !IsPrerequisiteCompatibleWithNarrowScope(narrowQualifier, prerequisites)
                        || !HasRelatedPrerequisiteEvidence(prerequisites, fact, facts, question))
                        return false;
                    hasNarrowConflict = true;
                }
            }
            return hasNarrowConflict;
        }

        internal static bool IsConditionallyResolvedCapabilityConflict(
            string question, string answer, string evidence, KnowledgeV2Record conflictingRecord)
        {
            if (conflictingRecord == null) return false;
            Func<string, string> clean = value => (value ?? string.Empty)
                .Replace("\r", " ").Replace("\n", " ").Trim();
            Func<List<string>, string> join = values => string.Join("、",
                (values ?? new List<string>()).Select(clean).Where(value => value.Length > 0));
            var extendedEvidence = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(evidence))
                extendedEvidence.AppendLine(evidence.TrimEnd());
            // The atomic index can find a relevant conflicting record outside the
            // top-ranked AI context window. Add that exact approved record to the
            // same semantic validator input so it cannot be silently ignored.
            extendedEvidence.AppendLine("V2知识999999：");
            extendedEvidence.Append("问题：").AppendLine(clean(conflictingRecord.Title));
            extendedEvidence.Append("答案：").AppendLine(clean(conflictingRecord.Answer));
            extendedEvidence.Append("Subject：").Append(clean(conflictingRecord.Subject))
                .Append("；Intent：").Append(clean(conflictingRecord.Intent))
                .Append("；Predicate：").AppendLine(clean(conflictingRecord.Predicate));
            extendedEvidence.Append("Entities：").AppendLine(join(conflictingRecord.Entities));
            extendedEvidence.Append("Aliases：").AppendLine(join(conflictingRecord.Aliases));
            extendedEvidence.Append("商品ID：").AppendLine(join(conflictingRecord.ProductIds));
            extendedEvidence.Append("适用条件：").AppendLine(join(conflictingRecord.Conditions));
            extendedEvidence.Append("必要上下文：").AppendLine(join(conflictingRecord.RequiredContext));
            extendedEvidence.Append("排除条件：").AppendLine(join(conflictingRecord.Exclusions));
            return HasConditionallyQualifiedCapabilityAnswer(
                question, answer, extendedEvidence.ToString());
        }

        private static bool HasDirectConclusionEvidence(
            string claim, string productId, string question,
            List<ApprovedFact> approved, string authoritativeEvidence,
            string scopeClaim = null)
        {
            var objectScopeClaim = string.IsNullOrWhiteSpace(scopeClaim) ? claim : scopeClaim;
            var normalizedClaim = KnowledgeEngineV2Semantics.Compact(NormalizeDerivedConclusion(claim));
            if (normalizedClaim.Length == 0) return false;
            var scopedQuestion = productId == null ? question : QuestionForProduct(question, productId);
            if (productId != null && !string.IsNullOrWhiteSpace(scopedQuestion))
            {
                foreach (var fact in approved ?? new List<ApprovedFact>())
                {
                    if (!fact.Products.Contains(productId, StringComparer.OrdinalIgnoreCase)) continue;
                    foreach (var candidate in ConclusionEvidenceClauses(fact.Answer))
                    {
                        if (!ClauseOwnsProduct(fact, candidate, productId)) continue;
                        if (!ContainsNormalizedConclusion(candidate, normalizedClaim)
                            && !HasSemanticConclusionEvidence(claim, candidate, fact, scopedQuestion, objectScopeClaim)) continue;
                        if (!NamedObjectScopeCompatible(objectScopeClaim, candidate, scopedQuestion,
                            NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)) continue;
                        if (!QualifiersCompatible(claim, candidate + "；" + fact.Conditions, scopedQuestion)) continue;
                        return true;
                    }
                }
                return false;
            }

            // Product-scoped conclusions may never borrow an unscoped store prompt
            // or another product's answer line as evidence.
            if (productId != null) return false;
            foreach (var fact in approved ?? new List<ApprovedFact>())
            {
                if (fact.Products.Count > 0) continue;
                foreach (var candidate in ConclusionEvidenceClauses(fact.Answer))
                {
                    if (!ContainsNormalizedConclusion(candidate, normalizedClaim)
                        && !HasSemanticConclusionEvidence(claim, candidate, fact, question, objectScopeClaim)) continue;
                    if (!NamedObjectScopeCompatible(objectScopeClaim, candidate, question,
                        NamedObjects(fact.Answer).Count == 0 ? fact.Question : string.Empty)) continue;
                    if (!QualifiersCompatible(claim, candidate + "；" + fact.Conditions, question)) continue;
                    return true;
                }
            }
            var nonKnowledgeEvidence = authoritativeEvidence ?? string.Empty;
            foreach (var fact in approved ?? new List<ApprovedFact>())
                if (!string.IsNullOrWhiteSpace(fact.Answer))
                    nonKnowledgeEvidence = nonKnowledgeEvidence.Replace(fact.Answer, string.Empty);
            return ContainsNormalizedConclusion(nonKnowledgeEvidence, normalizedClaim)
                && NamedObjectScopeCompatible(objectScopeClaim, nonKnowledgeEvidence, question, string.Empty);
        }

        private static IEnumerable<string> ConclusionEvidenceClauses(string evidence)
        {
            // Keep the question marker and the hypothetical scope across comma
            // clauses. They cannot establish a current business state.
            foreach (Match sentence in Regex.Matches(evidence ?? string.Empty,
                @"[^。；;！？!?\r\n]+[！？!?]?"))
            {
                var text = sentence.Value.Trim();
                if (NonAssertiveConclusion.IsMatch(text)
                    || Regex.IsMatch(text, @"如果|假如|假设|假定|万一|只要|只有|仅当|除非|一旦|可能|也许|或许|疑似|大概|估计|听说|据说|不确定|未必|不一定|并非|不是|不代表|不意味着|无法确认|不能确认|没有证据|是否")) continue;
                foreach (var candidate in FactClauses(text))
                    if (!NonAssertiveConclusion.IsMatch(candidate.Trim()))
                        yield return candidate.Trim();
            }
        }

        private static bool ContainsNormalizedConclusion(string evidence, string normalizedClaim)
        {
            if (string.IsNullOrWhiteSpace(normalizedClaim)) return false;
            foreach (var clause in ConclusionEvidenceClauses(evidence))
            {
                var normalizedEvidence = KnowledgeEngineV2Semantics.Compact(NormalizeDerivedConclusion(clause));
                if (string.Equals(normalizedEvidence, normalizedClaim, StringComparison.OrdinalIgnoreCase))
                    return true;
                // Permit a subject-omitted result such as "已开通" to match
                // "会员已开通", but not arbitrary substring/negated/quoted matches.
                if (normalizedEvidence.EndsWith(normalizedClaim, StringComparison.OrdinalIgnoreCase))
                {
                    var prefix = normalizedEvidence.Substring(0, normalizedEvidence.Length - normalizedClaim.Length);
                    if (Regex.IsMatch(prefix,
                        @"^(?:您的?|本人的?|买家的?|当前|该)?(?:会员|账号|账户|订单|付款|支付|商品|设备|服务|功能|型号|规格|库存|物流|权益|资格|状态|套餐|会员卡|应用|软件|手机|电脑|电视)?(?:状态)?$"))
                        return true;
                }
            }
            return false;
        }

        private static int DetectPolarity(string value)
        {
            var compact = Compact(value);
            // Match negative alternatives first, consuming the entire phrase so
            // "不支持" cannot also count as positive "支持". Mixed claims have
            // no single polarity (e.g. A supports it but B does not).
            var matches = Regex.Matches(compact,
                @"(?<negative>不支持|不能用|不能够|不能|不可以|无法|不通用|不可用|不行|没有)|(?<positive>支持|可以|能用|能够|可用|通用|没问题)");
            var negative = matches.Cast<Match>().Any(x => x.Groups["negative"].Success);
            var positive = matches.Cast<Match>().Any(x => x.Groups["positive"].Success);
            if (negative == positive) return 0;
            return negative ? -1 : 1;
        }

        private static bool HasHighRiskUnsupportedClaim(string answer, string authoritativeEvidence)
        {
            var compactAnswer = Compact(answer);
            foreach (var term in HighRiskTerms)
            {
                var compactTerm = Compact(term);
                if (!compactAnswer.Contains(compactTerm)) continue;
                if (ContainsEvidence(authoritativeEvidence, term)) continue;
                if (Regex.IsMatch(compactAnswer,
                    @"(可以|会|将|已经|已|一定|保证|同意|为您|给您).{0,8}" + Regex.Escape(compactTerm)
                    + @"|" + Regex.Escape(compactTerm) + @".{0,8}(成功|完成|到账|通过|可以)"))
                {
                    return true;
                }
            }
            return false;
        }

        private static string BuildRegenerationInstruction(IEnumerable<string> issues)
        {
            return "上一版答案未通过发送前校验，必须重新生成。问题如下："
                + string.Join("；", issues ?? Enumerable.Empty<string>())
                + "。只输出修正后的买家回复，不要解释校验过程，不要提AI、知识库、系统提示词或内部规则。"
                + "严格使用店铺固定提示词、给出的知识和已确认订单事实作为事实边界；没有依据的价格、数字、时效、订单状态、退款、赔偿或售后承诺一律不要猜。"
                + "直接回答买家当前问题，保持简短自然；无法确认时明确说明并询问最少必要信息，或引导使用平台自助流程，不得要求人工审批。";
        }

        private static AnswerValidationResult SafeFallback(AnswerValidationResult result, string issue)
        {
            result.Action = AnswerValidationAction.SafeFallback;
            result.Issues.Add(issue);
            result.Reason = issue;
            return result;
        }

        private static bool ContainsEvidence(string compactEvidence, string value)
        {
            var compactValue = Compact(value);
            return compactValue.Length > 0 && Compact(compactEvidence).Contains(compactValue);
        }

        private static bool ContainsAny(string value, params string[] terms)
        {
            return terms.Any(x => value.IndexOf(Compact(x), StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static int CountAny(string value, params string[] terms)
        {
            return terms.Count(x => value.IndexOf(Compact(x), StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string Compact(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"[\s，。！？、；：,.!?:;\-—_()（）\[\]【】]+", string.Empty);
        }

        private static string Safe(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            value = Regex.Replace(value, @"(?<!\d)1\d{10}(?!\d)", "[手机号]");
            value = Regex.Replace(value, @"(?i)(验证码|校验码)[：:\s]*\d{4,8}", "$1：[已脱敏]");
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}
