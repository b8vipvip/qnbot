using Bot.ChromeNs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Bot.Knowledge
{
    internal static class KnowledgeEngineV2Semantics
    {
        private static readonly Regex HighRisk = new Regex(
            @"退款|退货|赔偿|投诉|差评|举报|仲裁|验证码|密码|身份证|银行卡|法律|起诉|封号|解封",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ContextCue = new Regex(
            @"^(?:这个|那个|这款|那款|这种|那种|它|这样|那样|上面|前面|刚才|然后呢|那呢|这个呢|那个呢|前一个|后一个|前面那个|后面那个|第(?:一|二|三|四|五|1|2|3|4|5)(?:个|款|件)|前者|后者|最后一个|另一个|其中一个|该商品|此商品|该产品|此产品|该会员|此会员|该套餐|此套餐|该设备|此设备)|^(?:可以吗|行吗|对吗|是不是|怎么弄|怎么办)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ContextFragmentUsage = new Regex(
            @"^(?:k歌|听歌|手机|电视|电视端|手机端|车机|车载|电脑|平板|投影|大屏|会员|账号)(?:用|呢|吗|用吗|能用吗|可以吗)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GenericReferenceSubject = new Regex(
            @"^(?:会员|账号|账户|订单|商品|产品|宝贝|设备|服务|套餐|权益|退款|充值|支付|付款)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PaymentMethodQuestion = new Regex(
            @"支付方式|付款方式|支付渠道|付款渠道|怎么付款|如何付款|如何使用微信|怎么使用微信|(?:怎么|如何)(?:使用|用)?(?:微信|支付宝|支付|付款)|用什么(?:支付|付款)|支持.*(?:支付|付款|微信|支付宝)|能用.*(?:微信|支付宝)|(?:微信|支付宝).{0,4}(?:支持|可以|能用|能否|吗|怎么|如何)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PurchaseQuestion = new Regex(
            @"(?:哪里|在哪(?:里)?|在哪儿)(?:买|购买|下单)|(?:怎么|如何)(?:买|购买|下单)|购买链接|下单链接|购买渠道|下单入口",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TimeQuestion = new Regex(
            @"多久|多长时间|多长|什么时候|几天|时效|到账|有效期|期限",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TroubleshootingQuestion = new Regex(
            @"为什么|失败|不行|报错|异常|不能用|没反应|没到账|故障|找不到|查不到|无法找到|无法识别|失效|无效|过期|没有入口|绑定失败|充值失败|支付失败|无法登录|无法使用",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GreetingQuestion = new Regex(
            @"在吗|有人吗|你好|您好|哈喽",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AccountOwnershipQuestion = new Regex(
            @"用你们的号还是我的|自己号|自己的号|自己账号|自己的账号|账号.{0,6}扫码|扫码.{0,6}账号|扫码登录|我的号|你们的号|用谁的账号|账号归属|酷狗账号是手机号|账号是不是手机号|账号是否是手机号|账号是手机号|登录或绑定|绑定或登录|登录自己的|绑定自己的|登录本人|绑定本人|登录您自己的|绑定您自己的|用自己的账号|使用自己的账号|用本人账号|使用本人账号",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RedemptionCodeQuestion = new Regex(
            @"兑换码在哪里|兑换码怎么查看|兑换码如何查看|兑换码",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ValidityPeriodQuestion = new Regex(
            @"有效期|使用期限|会员时间|会员时长|使用时长|能用多久|用多久|几个月|几天|多久到期|到期时间|到期后|过期后|永久有效|永久使用|长期有效|月卡|年卡",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RenewalPolicyQuestion = new Regex(
            @"自动续费|自动扣费|续费|续订",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DeliveryQuestion = new Regex(
            @"发货|物流|快递|运单|发货状态|物流状态|没发货|未发货|没有发货|没显示发货|未显示发货",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DeliveryMethodQuestion = new Regex(
            @"发货方式|什么方式发货|怎么发货|如何发货|通过什么方式发货",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DeviceSupportQuestion = new Regex(
            @"(?:电视|tv|大屏|车机|手机|电脑|平板|设备|汽车|车辆|车型|车载|投影仪|投影|投屏|投播).{0,12}(?:支持|可以|能用|能不能|能否|可不可以|兼容|适配|适用|用于|使用吗)|(?:支持|兼容|适配|适用|用于).{0,8}(?:电视|tv|大屏|车机|手机|电脑|平板|设备|汽车|车辆|车型|车载|投影仪|投影|投屏|投播)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DeviceVersionQuestion = new Regex(
            @"(?:电视|tv|大屏|车载|汽车|投影仪).{0,8}(?:版本|版|端)|(?:版本|版|端).{0,8}(?:电视|tv|大屏|车载|汽车|投影仪)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ProductVariantQuestion = new Regex(
            @"^(?:(?:请问|想问下|我想问下)?(?:这是|这个是|这款是|该商品是|该产品是|商品是|产品是|属于|是否为|是不是|是)(?:电视端|电视版|tv版|大屏版|手机端|手机版|电脑端|pc版|车机端|车载版|平板端)(?:的吗|吗|呢)?|(?:请问|想问下|我想问下)?(?:电视端|电视版|tv版|大屏版|手机端|手机版|电脑端|pc版|车机端|车载版|平板端)(?:的吗|吗|呢|版本吗)|.*(?:商品|产品|链接|会员|电视).{0,8}(?:是|属于)(?:电视端|电视版|tv版|大屏版|手机端|手机版|电脑端|pc版|车机端|车载版|平板端)(?:的吗|吗|呢)?)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RequirementQuestion = new Regex(
            @"二维码|拍哪个|拍什么|发哪个|上传什么|提供什么|需要什么|需要提供哪些|需要提供什么|提供哪些|提供什么信息|需要哪些信息|要提供哪些信息|截图|哪张图|哪个页面|什么页面|需要拍.*页面|拍.*页面|提供.*照片|需要.*照片|拍.*截图|需要.*截图|资料|条件",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ProcedureQuestion = new Regex(
            @"流程|步骤|注意什么|需要注意|注意事项|怎么用|咋用|如何使用|怎么操作|如何操作|使用方法|操作方法|如何刷新|怎么刷新|刷新当前页面|刷新页面|按F5|F5刷新|怎么查找|如何查找|怎么查询|如何查询|怎么进入|如何进入|恢复出厂设置|拍了之后|拍完之后|提交之后|上传之后",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MembershipTypeQuestion = new Regex(
            @"豪华(?:VIP|会员)|超级(?:VIP|会员)|大屏VIP|电视端VIP|电视版VIP|TV版VIP|酷狗电视端VIP|哪种会员|哪类会员|什么类型的会员|会员类型|会员是.{0,8}(?:VIP|会员)|会员.{0,8}(?:电视端|电视版|TV版|大屏|手机端|手机会员|通用|等同|区别|计算)|电视端会员|电视版会员|手机端会员|电视端.{0,8}手机端.{0,8}会员|(?:等同于|通用吗|一样吗|有什么区别).{0,8}(?:电视|手机|影视)?会员|(?:电视|手机|影视)会员.{0,8}(?:等同|通用|一样|区别)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StockQuestion = new Regex(
            @"有货吗|还有货吗|有库存吗|库存还有|今天有货|现在有货|还能下单吗|目前可以下单吗|现在可以下单吗|能买到吗|(?:店里|本店|我们这边).{0,8}有没有.{0,8}(?:音乐会员|会员|套餐|商品)|有没有.{0,8}(?:音乐会员|会员套餐)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DownloadQuotaQuestion = new Regex(
            @"下载(?:额度|数量|次数)|每月.{0,8}下载|下载.{0,8}(?:多少|几首|额度)|多少首歌曲|歌曲.{0,8}下载",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PurchaseCapabilityQuestion = new Regex(
            @"能买吗|可以买吗|可不可以买|能不能买|能下单吗|可以下单吗|直接下单(?:就行|即可)?吗|下单就行吗",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CustomerServiceContactQuestion = new Regex(
            @"在哪里联系人工客服|怎么联系人工客服|如何联系人工客服|怎么转人工|如何转人工|转人工客服|联系人工客服",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DurationQuestion = new Regex(
            @"几分钟|多少分钟|几小时|多少小时|几周|处理多久|办理多久|需要多久|需要多长时间|多长时间|多长",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PriceValidityQuestion = new Regex(
            @"(?:多少钱|价格|费用|收费|金额|标价|月费|按月计费).{0,12}(?:有效期|使用期限|会员时间|会员时长|多久|多长|几天|几个月|一个月)|(?:有效期|使用期限|会员时间|会员时长).{0,12}(?:多少钱|价格|费用|收费|金额|标价|月费|按月计费)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NextStepQuestion = new Regex(
            @"还需要做什么|下一步|接下来|之后怎么|兑换成功后|成功后怎么|怎么查看|如何查看|在哪里获取|在哪获取|哪个页面|兑换码在哪里|兑换码怎么查看|兑换码如何查看",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DisplayTroubleshootingQuestion = new Regex(
            @"显示延迟|不显示|没显示|没有显示|显示不了|显示不出来|未显示|没显示发货|未显示发货",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ConversationFactSubject = new Regex(
            @"会员账号|支付方式|付款方式|会员卡|优惠券|订单金额|购买数量|购买次数|会员等级|会员时间|会员时长|使用期限|有效期|自动续费|二维码|兑换码|兑换|截图|标价|订单|会员|账号|账户|设备|商品|电视机?|手机|电脑|平板|应用|软件|套餐|库存|物流|快递|运单|网络|权益|资格|余额|积分|年龄|数量|件数|等级|系统|版本|地区|国家|平台|微信|支付宝|抖音|快手|酷狗|QQ|安卓|鸿蒙|Android|iOS|Windows|macOS|Linux|HarmonyOS|Mac|苹果|iPhone|发货|付款|支付|退款|登录|绑定|激活",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SensitiveConversationFact = new Regex(
            @"(?<!\d)1[3-9]\d{9}(?!\d)|(?<!\d)\d{8,15}(?!\d)|(?<!\d)\d{17}[0-9Xx](?!\d)|(?<!\d)\d{16,19}(?!\d)|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GenericSelfFact = new Regex(
            @"^(?:我|本人|用户|买家)?(?:目前|现在|当前|一直)?(?:(?<negative>不是|并非|没有|不|没|未)(?:是|有|属于|为|使用|在)?|(?:就是|属于|是|有|为|算是|使用|用的是|在))(?<term>[\p{L}\p{N}]{2,24})$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NamedObjectReference = new Regex(
            @"(?<key>对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务)\s*[:：=]\s*(?<value>[^:\s：=，,。；;！？!?]{1,48}?)(?=\s|[，,。；;！？!?]|(?:对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务)\s*[:：=]|价格|售价|金额|费用|收费|不支持|支持|兼容|不兼容|适配|数量|库存|发货|退款|到账|有效期|属性[:：=]|不依赖|依赖|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static KnowledgeV2Query Parse(string message, KnowledgeV2WorkingMemory memory)
        {
            return ParseWithObservationTime(message, memory, null);
        }

        internal static KnowledgeV2Query ParseWithObservationTime(
            string message, KnowledgeV2WorkingMemory memory, DateTime? observedAt)
        {
            message = (message ?? string.Empty).Trim();
            var observationTime = observedAt ?? DateTime.Now;
            // A delayed event must not borrow newer conversation state. It is
            // still parsed as a standalone message, but cannot regress working memory
            // or contribute its stale text as current condition evidence.
            var staleObservation = memory != null && memory.LastObservedAt > observationTime;
            if (staleObservation) memory = null;
            var query = new KnowledgeV2Query
            {
                Original = message,
                Normalized = Compact(message),
                Intent = DetectIntent(message),
                Predicate = DetectPredicate(message),
                Entities = ExtractEntities(message),
                ObjectReferences = ExtractNamedObjectReferences(message),
                ContextDependent = IsContextDependent(message)
                    || HasImplicitContextDependency(message, memory, observationTime),
                WorkingMemoryReason = string.Empty,
                CurrentConditionEvidence = staleObservation ? string.Empty : BuildCurrentConditionEvidence(message)
            };
            query.Subject = ResolveSubject(message, query.Entities);
            query.ObservedAt = observationTime;
            var memoryProducts = memory == null ? new List<string>()
                : (memory.Entities ?? new List<string>()).Where(IsProductEntity)
                    .Select(x => x.Substring("product:".Length))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var memoryProductEntities = memoryProducts.Select(id => "product:" + id).ToList();
            var explicitProducts = query.Entities.Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var explicitProductSwitch = memory != null && explicitProducts.Count > 0
                && (memory.ProductEvidenceConflict
                    || !new HashSet<string>(memoryProducts, StringComparer.OrdinalIgnoreCase).SetEquals(explicitProducts));
            if (HasMultipleObjectValuesPerKind(query.ObjectReferences)
                && !HasCollectiveConversationFactScope(message)
                && !HasIndependentObjectAssertions(message, query.ObjectReferences))
                query.ObjectEvidenceConflict = true;
            // Context dependency has already been classified from the buyer's
            // complete semantic frame above. Working Memory may resolve that
            // dependency, but must never reclassify a self-contained question.

            if (query.ContextDependent && memory != null && memory.UpdatedAt >= DateTime.Now.AddMinutes(-45))
            {
                var currentProducts = query.Entities.Where(IsProductEntity).ToList();
                if (currentProducts.Count == 0)
                {
                    if (memory.ProductReferenceOverflow)
                    {
                        // The original product list was truncated. An ordinal cannot
                        // safely address an item whose position may have been dropped.
                        query.ProductEvidenceConflict = true;
                        query.ProductReferenceOverflow = true;
                        query.Entities.AddRange(memoryProductEntities);
                    }
                    else if (memoryProducts.Count > 1)
                    {
                        // If both product and model lists are ambiguous, an
                        // unqualified "first one" cannot choose which dimension.
                        var objectScopeAmbiguous = HasMultipleObjectValuesPerKind(memory.ObjectReferences);
                        var explicitlyTargetsProduct = HasExplicitOrdinalTarget(query.Normalized,
                            @"商品|产品|宝贝");
                        var ordinalIndex = ResolveOrdinalProductIndex(query.Normalized, memoryProducts.Count);
                        if (!objectScopeAmbiguous || explicitlyTargetsProduct)
                        {
                            if (ordinalIndex >= 0 && ordinalIndex < memoryProducts.Count)
                            {
                                query.Entities.Add(memoryProductEntities[ordinalIndex]);
                                query.IsOrdinalProductReference = true;
                                query.WorkingMemoryReason = "按会话中明确的商品序号指代解析范围";
                            }
                            else
                            {
                                query.ProductEvidenceConflict = true;
                                query.Entities.AddRange(memoryProductEntities);
                            }
                        }
                        else
                        {
                            query.ProductEvidenceConflict = true;
                            query.Entities.AddRange(memoryProductEntities);
                        }
                    }
                    else if (memory.ProductEvidenceConflict)
                    {
                        query.ProductEvidenceConflict = true;
                        query.Entities.AddRange(memoryProductEntities);
                    }
                    else if (memory.Entities != null)
                    {
                        query.Entities.AddRange(query.Entities.Count == 0
                            ? memory.Entities : memory.Entities.Where(IsProductEntity));
                    }
                }
                if (query.ObjectReferences.Count == 0 && !explicitProductSwitch)
                {
                    var memoryObjects = (memory.ObjectReferences ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var objectGroups = memoryObjects.GroupBy(x => x.Split(':')[0],
                        StringComparer.OrdinalIgnoreCase).ToList();
                    var ambiguousObjectGroups = objectGroups.Where(g => g.Count() > 1).ToList();
                    if (memory.ObjectReferenceOverflow)
                    {
                        query.ObjectReferenceOverflow = true;
                        query.ObjectEvidenceConflict = true;
                        query.ObjectReferences.AddRange(memoryObjects);
                    }
                    else if (ambiguousObjectGroups.Count == 0 && memoryObjects.Count > 0)
                    {
                        // One value per attribute kind (e.g. model A + red + 55-inch)
                        // is one composite object, not three alternatives.
                        query.ObjectReferences.AddRange(memoryObjects);
                        if (memoryObjects.Count == 1)
                            query.ResolvedObjectReference = memoryObjects[0];
                        query.WorkingMemoryReason = "按会话中唯一的复合型号/规格对象补全指代";
                    }
                    else if (ambiguousObjectGroups.Count == 1 && objectGroups.Count == 1)
                    {
                        var explicitlyTargetsObject = HasExplicitOrdinalTarget(query.Normalized,
                            @"型号|规格|颜色|尺寸|版本|款式|配置|套餐|部件|对象");
                        var productScopeAmbiguous = memoryProducts.Count > 1
                            || (query.Entities ?? new List<string>()).Where(IsProductEntity)
                                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
                        var objectIndex = ResolveOrdinalProductIndex(query.Normalized,
                            ambiguousObjectGroups[0].Count());
                        if ((!productScopeAmbiguous || explicitlyTargetsObject)
                            && objectIndex >= 0 && objectIndex < ambiguousObjectGroups[0].Count())
                        {
                            query.ResolvedObjectReference = ambiguousObjectGroups[0].ElementAt(objectIndex);
                            query.ObjectReferences.Add(query.ResolvedObjectReference);
                            query.IsOrdinalObjectReference = true;
                            query.WorkingMemoryReason = "按会话中明确的型号/规格序号指代解析对象";
                        }
                        else
                        {
                            query.ObjectEvidenceConflict = true;
                            query.ObjectReferences.AddRange(memoryObjects);
                        }
                    }
                    else if (memoryObjects.Count > 0)
                    {
                        // Multiple competing values across several attribute kinds
                        // have no reliable pairing; do not guess a composite object.
                        query.ObjectEvidenceConflict = true;
                        query.ObjectReferences.AddRange(memoryObjects);
                    }
                    else if (memory.ObjectEvidenceConflict)
                        query.ObjectEvidenceConflict = true;
                }
                if (string.IsNullOrWhiteSpace(query.Subject)) query.Subject = memory.Subject;
                if (query.Intent == "general") query.Intent = memory.Intent;
                if (query.Predicate == "general") query.Predicate = memory.Predicate;
                if (string.IsNullOrWhiteSpace(query.WorkingMemoryReason))
                    query.WorkingMemoryReason = "当前消息缺少完整主体，仅补全最近明确业务对象";
            }
            if (query.Entities.Where(IsProductEntity).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 10)
            {
                query.ProductReferenceOverflow = true;
                query.ProductEvidenceConflict = true;
            }
            if ((query.ObjectReferences ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 10)
            {
                query.ObjectReferenceOverflow = true;
                query.ObjectEvidenceConflict = true;
            }
            query.ObjectReferences = (query.ObjectReferences ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            var queryEntities = query.Entities ?? new List<string>();
            query.Entities = queryEntities.Where(IsProductEntity)
                .Concat(query.ObjectReferences ?? new List<string>())
                .Concat(queryEntities.Where(x => !IsProductEntity(x)))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();
            // Hydrate scoped, non-conflicted facts only after ordinal pronouns have
            // been resolved and the final product scope is known.
            var currentFacts = !staleObservation
                && query.ObservedAt >= DateTime.Now.AddMinutes(-45)
                && query.ObservedAt <= DateTime.Now.AddMinutes(2)
                ? ExtractConversationFacts(message, query, memory, query.ObservedAt)
                : new List<KnowledgeV2ConversationFact>();
            var updatedFactKeys = new HashSet<string>(
                currentFacts.Select(FactStateKey), StringComparer.OrdinalIgnoreCase);
            var activeFacts = memory != null && memory.UpdatedAt >= DateTime.Now.AddMinutes(-45)
                ? (memory.FactStates ?? new List<KnowledgeV2ConversationFact>())
                    .Where(x => x != null && x.ObservedAt >= DateTime.Now.AddMinutes(-45)
                        && !updatedFactKeys.Contains(FactStateKey(x)))
                    .ToList()
                : new List<KnowledgeV2ConversationFact>();
            var requestedProductIds = query.Entities.Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var requestedObjects = (query.ObjectReferences ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var relevantFacts = ScopeConversationFactsToQueryContext(
                activeFacts.Concat(currentFacts).Where(x =>
                    (string.IsNullOrWhiteSpace(x.ProductId)
                        || (!query.ProductEvidenceConflict && requestedProductIds.Count > 0
                            && requestedProductIds.Contains(x.ProductId, StringComparer.OrdinalIgnoreCase)))
                    && IsConversationFactObjectApplicable(x, requestedObjects, query.ObjectEvidenceConflict)),
                query, requestedProductIds, memoryProducts)
                .OrderByDescending(x => x.ObservedAt)
                .Take(32)
                .ToList();
            query.ContextFacts = relevantFacts;
            query.ConditionEvidence = string.Join("；", relevantFacts
                .Where(x => !x.IsConflicted && !string.IsNullOrWhiteSpace(x.Evidence))
                .Select(x => (string.IsNullOrWhiteSpace(x.ProductId) ? string.Empty : "商品ID:" + x.ProductId + " ")
                    + (string.IsNullOrWhiteSpace(x.ObjectId) ? string.Empty : x.ObjectId + " ")
                    + x.Evidence));
            return query;
        }

        private static bool HasIndependentObjectAssertions(string message, IList<string> objects)
        {
            // "型号:A 数量3件，型号:B 数量2件" is two explicit observations,
            // unlike "型号:A 型号:B 支持吗" or an unresolved ordinal.
            var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            var relationship = false;
            foreach (var clause in CurrentConditionClauses(message))
            {
                var refs = ExtractNamedObjectReferences(clause);
                if (refs.Count == 0) continue;
                List<string> from, to;
                bool depends;
                if (TryParseExplicitDependency(clause, out from, out to, out depends))
                {
                    relationship = true;
                    count++;
                    foreach (var item in from.Concat(to)) owned.Add(item);
                    continue;
                }
                if (HasMultipleObjectValuesPerKind(refs)
                    || !Regex.IsMatch(clause, @"\d+(?:\.\d+)?(?:件|台|张|份|套|个|元|天|月|年|次|GB|TB|%)|已开通|未开通|已激活|未激活|支持|兼容|适配|有货|缺货|属性[:：=]",
                        RegexOptions.IgnoreCase)) return false;
                count++;
                foreach (var item in refs) owned.Add(item);
            }
            return (count >= 2 || relationship) && owned.SetEquals(objects ?? new List<string>());
        }

        private static bool TryParseExplicitDependency(string clause, out List<string> from,
            out List<string> to, out bool depends)
        {
            from = null; to = null; depends = false;
            var clean = Regex.Replace(clause ?? "",
                @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}", "");
            var match = Regex.Match(clean, @"^(?<left>.+?)(?<negative>不)?依赖(?<right>.+)$");
            if (!match.Success) return false;
            from = ExtractNamedObjectReferences(match.Groups["left"].Value);
            to = ExtractNamedObjectReferences(match.Groups["right"].Value);
            if (from.Count == 0 || to.Count == 0 || from.Count > 5 || to.Count > 5
                || HasMultipleObjectValuesPerKind(from) || HasMultipleObjectValuesPerKind(to)
                || new HashSet<string>(from, StringComparer.OrdinalIgnoreCase).SetEquals(to)
                || NamedObjectReference.Replace(match.Groups["left"].Value, "").Trim().Length != 0
                || NamedObjectReference.Replace(match.Groups["right"].Value, "").Trim().Length != 0)
                return false;
            depends = !match.Groups["negative"].Success;
            return true;
        }

        private static string CanonicalRelationObject(IEnumerable<string> references)
        {
            return string.Join("+", references.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Replace(':', '=').ToLowerInvariant()));
        }

        private static bool HasMultipleObjectValuesPerKind(IEnumerable<string> objectReferences)
        {
            return (objectReferences ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .GroupBy(x => x.Split(':')[0], StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
        }

        private static bool HasExplicitOrdinalTarget(string normalized, string targetPattern)
        {
            var ordinal = @"(?:第(?:一|二|三|四|五|1|2|3|4|5)(?:个|款|件)?|前者|后者|前一个|后一个|前面那个|后面那个|最后一个|最后一款)";
            return Regex.IsMatch(normalized ?? string.Empty,
                    @"(?:" + targetPattern + @").{0,4}" + ordinal, RegexOptions.IgnoreCase)
                || Regex.IsMatch(normalized ?? string.Empty,
                    ordinal + @".{0,4}(?:" + targetPattern + @")", RegexOptions.IgnoreCase);
        }

        private static int ResolveOrdinalProductIndex(string normalized, int count)
        {
            if (count < 2) return -1;
            var value = Regex.Replace(normalized ?? string.Empty,
                @"^(?:商品|产品|宝贝|型号|规格|颜色|尺寸|版本|款式|配置|套餐|部件|对象)+", string.Empty);
            if (count == 2 && (value.StartsWith("前者", StringComparison.Ordinal)
                || value.StartsWith("前一个", StringComparison.Ordinal)
                || value.StartsWith("前面那个", StringComparison.Ordinal))) return 0;
            if (count == 2 && (value.StartsWith("后者", StringComparison.Ordinal)
                || value.StartsWith("后一个", StringComparison.Ordinal)
                || value.StartsWith("后面那个", StringComparison.Ordinal))) return 1;
            if (value.StartsWith("最后一个", StringComparison.Ordinal)
                || value.StartsWith("最后一款", StringComparison.Ordinal)) return count - 1;
            var match = Regex.Match(value, @"^第(?<index>[一二三四五12345])(?:个|款|件)");
            if (!match.Success) return -1;
            var token = match.Groups["index"].Value;
            var index = token == "一" || token == "1" ? 0
                : token == "二" || token == "2" ? 1
                : token == "三" || token == "3" ? 2
                : token == "四" || token == "4" ? 3 : 4;
            return index < count ? index : -1;
        }

        internal static bool IsProductEntity(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && value.StartsWith("product:", StringComparison.OrdinalIgnoreCase);
        }

        public static string DetectIntent(string text)
        {
            var value = Compact(text);
            if (value.Length == 0) return "general";

            // Resolve explicit symptoms before broad time/capability words:
            // "会员时间显示延迟" is troubleshooting, while "退款多久" is time.
            if (GreetingQuestion.IsMatch(value)
                || Regex.IsMatch(text ?? string.Empty, @"\b(?:hello|hi)\b", RegexOptions.IgnoreCase)) return "greeting";
            if (AccountOwnershipQuestion.IsMatch(value)) return "account_binding";
            if (DisplayTroubleshootingQuestion.IsMatch(value)) return "troubleshoot";
            if (PriceValidityQuestion.IsMatch(value)) return "price";
            if (ValidityPeriodQuestion.IsMatch(value) || DurationQuestion.IsMatch(value)
                || TimeQuestion.IsMatch(value)) return "time";
            if (Regex.IsMatch(value, @"退款|退费|退钱|退货|售后|赔偿|投诉")) return "after_sale";
            if (TroubleshootingQuestion.IsMatch(value)) return "troubleshoot";
            if (PaymentMethodQuestion.IsMatch(value)) return "payment_method";
            if (Regex.IsMatch(value, @"多少钱|价格|费用|收费|金额|标价|月费|按月计费")) return "price";
            if (MembershipTypeQuestion.IsMatch(value)) return "capability";
            if (DownloadQuotaQuestion.IsMatch(value)) return "capability";
            if (DeviceVersionQuestion.IsMatch(value)) return "capability";
            if (StockQuestion.IsMatch(value)) return "capability";
            if (PurchaseCapabilityQuestion.IsMatch(value) || PurchaseQuestion.IsMatch(value)) return "purchase";
            if (DeliveryMethodQuestion.IsMatch(value)) return "how_to";
            if (DeviceSupportQuestion.IsMatch(value)) return "capability";
            if (CustomerServiceContactQuestion.IsMatch(value)) return "how_to";
            if (RequirementQuestion.IsMatch(value)
                || Regex.IsMatch(value, @"要什么|什么型号|型号要求|拍摄什么|需要提供|要提供")) return "requirements";
            if (ProcedureQuestion.IsMatch(value)) return "how_to";
            if (NextStepQuestion.IsMatch(value)
                || Regex.IsMatch(value, @"怎么|如何|步骤|操作|登录|绑定|充值方法|怎么充|咋用|激活|开通|在哪里|在哪|哪个")) return "how_to";
            if (Regex.IsMatch(value, @"会员类型|是什么会员|什么会员|会员权益|权益|功能|k歌|听歌")) return "capability";
            if (RenewalPolicyQuestion.IsMatch(value)
                || Regex.IsMatch(value, @"是不是|是否|能不能|能否|可以|支持|可不可以|会员吗|能用吗|可以用吗|能使用吗|可以使用吗|可使用吗|会不会|会影响|是否影响|会开启|会关闭")) return "capability";
            return "general";
        }

        internal static bool IsProductVariantQuestion(string text)
        {
            var value = Compact(text);
            return HasProductVariantToken(value) && ProductVariantQuestion.IsMatch(value);
        }

        private static bool HasProductVariantToken(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            return value.IndexOf("电视端", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("电视版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("tv版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("大屏版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("手机端", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("手机版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("电脑端", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("pc版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("车机端", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("车载版", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("平板端", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string DetectPredicate(string text)
        {
            var value = Compact(text);
            if (value.Length == 0) return "general";

            // Resolve specific business predicates before broad procedure/troubleshooting
            // labels. Refund duration remains a time question, while "退货流程" is
            // refund_policy rather than a generic procedure.
            if (GreetingQuestion.IsMatch(value)) return "greeting";
            if (RedemptionCodeQuestion.IsMatch(value)) return "redemption_code";
            if (AccountOwnershipQuestion.IsMatch(value)) return "account_binding";
            if (PriceValidityQuestion.IsMatch(value)) return "price_validity";
            if (MembershipTypeQuestion.IsMatch(value)) return "membership_type";
            if (DownloadQuotaQuestion.IsMatch(value)) return "usage_quota";
            if (HasProductVariantToken(value) && ProductVariantQuestion.IsMatch(value)) return "product_variant";
            if (DeviceSupportQuestion.IsMatch(value) || DeviceVersionQuestion.IsMatch(value)) return "device_support";
            if (StockQuestion.IsMatch(value)) return "inventory_status";
            if (PurchaseCapabilityQuestion.IsMatch(value)) return "purchase_channel";
            if (CustomerServiceContactQuestion.IsMatch(value)) return "customer_service_contact";
            if (PaymentMethodQuestion.IsMatch(value)) return "payment_method";
            if (DeliveryMethodQuestion.IsMatch(value)) return "delivery_method";
            if (DisplayTroubleshootingQuestion.IsMatch(value))
                return DeliveryQuestion.IsMatch(value) ? "delivery_status" : "troubleshooting";
            if (RenewalPolicyQuestion.IsMatch(value)) return "renewal_policy";
            if (ValidityPeriodQuestion.IsMatch(value)) return "validity_period";
            if (DurationQuestion.IsMatch(value) || TimeQuestion.IsMatch(value)) return "time";
            if (DeliveryQuestion.IsMatch(value)) return "delivery_status";
            if (Regex.IsMatch(value, @"退款|退费|退钱|退货|赔偿|售后|投诉")) return "refund_policy";
            if (TroubleshootingQuestion.IsMatch(value)) return "troubleshooting";
            if (RequirementQuestion.IsMatch(value)) return "requirements";
            if (ProcedureQuestion.IsMatch(value)) return "procedure";
            if (PurchaseQuestion.IsMatch(value)) return "purchase_channel";
            if (Regex.IsMatch(value, @"多少钱|价格|费用|收费|金额|标价|月费|按月计费")) return "price";
            if (Regex.IsMatch(value, @"登录|绑定|账号")) return "account_binding";
            if (Regex.IsMatch(value, @"是什么会员|什么会员|是不是.*会员|会员吗|电视会员|tv会员")) return "membership_type";
            // Device-specific support takes precedence over generic feature support.
            if (Regex.IsMatch(value, @"k歌|听歌|功能|权益|会影响|是否影响|支持吗|是否支持|能用吗|可以用吗|可用吗|能不能用|能否使用|能使用吗|可以使用吗|可使用吗|兼容吗|适配吗|有没有这个功能")) return "feature_support";
            if (RequirementQuestion.IsMatch(value)
                || Regex.IsMatch(value, @"需要什么|提供什么|要什么|资料|条件|截图|需要什么型号|什么型号|型号要求")) return "requirements";
            if (NextStepQuestion.IsMatch(value)
                || Regex.IsMatch(value, @"充值|怎么充|如何充|激活|开通|兑换成功")) return "activation_method";
            return "general";
        }

        public static List<string> ExtractEntities(string value)
        {
            var result = new List<string>();
            value = value ?? string.Empty;
            // Structured product identifiers are useful retrieval keys, but arbitrary
            // 8-16 digit values are often phone numbers, account IDs or order numbers.
            // Only explicit product/item labels and known product URL forms become entities.
            foreach (var productId in ExtractProductIds(value))
                result.Add("product:" + productId);
            foreach (Match match in Regex.Matches(value,
                @"会员时间|会员时长|使用期限|使用时长|有效期|自动续费|自动扣费|二维码|兑换码|兑换|物流状态|发货状态|快递|运单|标价|截图|超级会员|豪华会员|电视机|电视|TV|大屏|车机|手机|电脑|平板|自己号|账号|会员|K歌|充值|支付|付款|验证码|订单|退款|发货|物流|支付宝|微信|APP|软件|TCL|海信|创维|小米|华为",
                RegexOptions.IgnoreCase))
            {
                result.Add(NormalizeEntity(match.Value));
            }
            foreach (Match match in Regex.Matches(value,
                @"[\u4e00-\u9fff]{2,8}(?=(?:音乐|视频|应用|软件|APP|TV))",
                RegexOptions.IgnoreCase))
            {
                result.Add(match.Value);
            }
            return result.Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static string ResolveSubject(string text, IEnumerable<string> entities)
        {
            var list = (entities ?? Enumerable.Empty<string>()).Where(x => !x.StartsWith("product:", StringComparison.Ordinal)).ToList();
            var selected = new List<string>();
            var appMatch = Regex.Match(text ?? string.Empty,
                @"[\u4e00-\u9fff]{2,8}(?=(?:音乐|视频|应用|软件|APP|TV))",
                RegexOptions.IgnoreCase);
            if (appMatch.Success) selected.Add(appMatch.Value);
            var preferred = new[] { "电视", "TV", "车机", "手机", "电脑", "平板", "二维码", "兑换码", "自动续费", "有效期", "物流", "发货", "会员时间", "会员", "K歌", "账号", "微信", "支付宝", "支付", "付款" };
            selected.AddRange(preferred.Where(x => list.Any(y => string.Equals(x, y, StringComparison.OrdinalIgnoreCase))));
            selected = selected.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
            if (selected.Count > 0) return string.Join("/", selected);
            var cleaned = Regex.Replace((text ?? string.Empty).Trim(), @"^(这个|那个|这款|那款|请问|想问下)+", string.Empty);
            cleaned = Regex.Replace(cleaned, @"[？?！!。,.，]", string.Empty).Trim();
            return cleaned.Length <= 18 ? cleaned : string.Empty;
        }

        public static string NormalizeType(string value)
        {
            value = (value ?? string.Empty).Trim().ToLowerInvariant();
            switch (value)
            {
                case "business_fact":
                case "procedure":
                case "presale":
                case "order_rule":
                case "after_sale":
                case "safety_rule":
                case "fixed_reply":
                case "product_knowledge":
                case "learning_candidate":
                case "temporary":
                    return value;
                default:
                    return "business_fact";
            }
        }

        public static string NormalizeIntent(string value)
        {
            value = (value ?? string.Empty).Trim().ToLowerInvariant();
            return string.IsNullOrWhiteSpace(value) ? "general" : value;
        }

        public static string NormalizePredicate(string value)
        {
            value = (value ?? string.Empty).Trim().ToLowerInvariant();
            return string.IsNullOrWhiteSpace(value) ? "general" : value;
        }

        public static string Compact(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"[\s，。！？、；：,.!?:;\-—_()（）\[\]【】]+", string.Empty);
        }

        public static double TextSimilarity(string left, string right)
        {
            left = Compact(left);
            right = Compact(right);
            if (left.Length == 0 || right.Length == 0) return 0;
            if (left == right) return 1;
            if (Math.Min(left.Length, right.Length) >= 4 && (left.Contains(right) || right.Contains(left))) return 0.93;
            var a = Ngrams(left, 2);
            var b = Ngrams(right, 2);
            if (a.Count == 0 || b.Count == 0) return 0;
            var common = a.Intersect(b, StringComparer.Ordinal).Count();
            return Clamp((2.0 * common) / (a.Count + b.Count));
        }

        public static HashSet<string> Ngrams(string value, int n)
        {
            value = Compact(value);
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (value.Length < n) return set;
            for (var i = 0; i <= value.Length - n; i++) set.Add(value.Substring(i, n));
            return set;
        }

        public static List<string> RecallNgrams(string value, int n, int maxCount)
        {
            return RecallNgramsFromCompact(Compact(value), n, maxCount);
        }

        // Index builders already hold Compact() output; reuse it instead of
        // running the same regex normalization a second time for every alias.
        internal static List<string> RecallNgramsFromCompact(string value, int n, int maxCount)
        {
            value = value ?? string.Empty;
            var ordered = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (n <= 0 || value.Length < n || maxCount <= 0) return ordered;
            for (var i = 0; i <= value.Length - n; i++)
            {
                var gram = value.Substring(i, n);
                if (seen.Add(gram)) ordered.Add(gram);
            }
            if (ordered.Count <= maxCount) return ordered;
            if (maxCount == 1) return new List<string> { ordered[ordered.Count / 2] };

            // Deterministic even sampling preserves beginning/middle/end coverage.
            // HashSet enumeration order must never decide which query terms get indexed.
            var sampled = new List<string>(maxCount);
            for (var i = 0; i < maxCount; i++)
            {
                var index = (int)Math.Round((double)i * (ordered.Count - 1) / (maxCount - 1));
                var gram = ordered[index];
                if (!sampled.Contains(gram)) sampled.Add(gram);
            }
            return sampled;
        }

        // Allocation-bounded variant for bulk index construction. Callers reuse the
        // scratch set/list across aliases and add selected grams directly to the
        // destination posting-key set instead of allocating a result list per alias.
        internal static void AddRecallNgramsFromCompact(string value, int n, int maxCount,
            HashSet<string> target, HashSet<string> scratchSeen, List<string> scratchOrdered)
        {
            if (target == null || scratchSeen == null || scratchOrdered == null) return;
            value = value ?? string.Empty;
            scratchSeen.Clear();
            scratchOrdered.Clear();
            if (n <= 0 || value.Length < n || maxCount <= 0) return;
            for (var i = 0; i <= value.Length - n; i++)
            {
                var gram = value.Substring(i, n);
                if (scratchSeen.Add(gram)) scratchOrdered.Add(gram);
            }
            if (scratchOrdered.Count <= maxCount)
            {
                foreach (var gram in scratchOrdered) target.Add(gram);
                return;
            }
            if (maxCount == 1)
            {
                target.Add(scratchOrdered[scratchOrdered.Count / 2]);
                return;
            }

            // The destination HashSet performs the same duplicate suppression as
            // the old sampled List, while preserving the exact deterministic indices.
            for (var i = 0; i < maxCount; i++)
            {
                var index = (int)Math.Round((double)i * (scratchOrdered.Count - 1) / (maxCount - 1));
                target.Add(scratchOrdered[index]);
            }
        }

        // One semantic-completeness contract is shared by context classification,
        // contextual rewriting and the final direct-answer gate. It deliberately
        // covers every recognized intent/predicate pair instead of special-casing
        // individual phrases such as price questions.
        public static bool HasExplicitSemanticFrame(string message)
        {
            return !string.Equals(DetectIntent(message), "general", StringComparison.Ordinal)
                && !string.Equals(DetectPredicate(message), "general", StringComparison.Ordinal);
        }

        public static bool HasExplicitSubject(string message)
        {
            return ExtractEntities(message).Count > 0
                || ExtractNamedObjectReferences(message).Count > 0;
        }

        internal static bool IsGenericReferenceSubject(string value)
        {
            return GenericReferenceSubject.IsMatch(Compact(value));
        }

        internal static bool HasExplicitConcreteSubject(string message)
        {
            return ExtractEntities(message).Any(x => IsProductEntity(x) || !GenericReferenceSubject.IsMatch(x))
                || ExtractNamedObjectReferences(message).Count > 0;
        }

        private static bool HasImplicitContextDependency(
            string message, KnowledgeV2WorkingMemory memory, DateTime observedAt)
        {
            if (memory == null || memory.UpdatedAt < observedAt.AddMinutes(-45)
                || memory.UpdatedAt > observedAt.AddMinutes(1))
                return false;

            var compact = Compact(message);
            if (compact.Length == 0 || compact.Length > 8 || !HasExplicitSemanticFrame(message))
                return false;
            if (string.Equals(DetectIntent(message), "greeting", StringComparison.OrdinalIgnoreCase)
                || string.Equals(DetectPredicate(message), "greeting", StringComparison.OrdinalIgnoreCase))
                return false;
            if (ExtractProductIds(message).Count > 0 || ExtractNamedObjectReferences(message).Count > 0)
                return false;

            var hasPriorScope = memory.ProductReferenceOverflow || memory.ObjectReferenceOverflow
                || memory.ProductEvidenceConflict || memory.ObjectEvidenceConflict
                || (memory.Entities ?? new List<string>()).Any(x =>
                    IsProductEntity(x) || !IsGenericReferenceSubject(x))
                || (memory.ObjectReferences ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x));
            if (!hasPriorScope) return false;

            // A device mentioned after "支持/兼容/适配" is the requested target,
            // not necessarily the product being discussed. In a short question it
            // may inherit the prior product only when no concrete subject precedes
            // that predicate.
            var capabilityBoundary = Regex.Match(compact,
                @"支持|兼容|适配|用于|适用于|能用|能不能|能否|可不可以|可以", RegexOptions.IgnoreCase);
            if (DeviceSupportQuestion.IsMatch(compact) && capabilityBoundary.Success)
                return !HasExplicitConcreteSubject(compact.Substring(0, capabilityBoundary.Index));

            // A short, subjectless semantic question ("多少钱", "多久", "怎么用")
            // becomes a follow-up only when this same conversation has a recent
            // product/object scope. Without that evidence it remains standalone.
            return !HasExplicitConcreteSubject(message);
        }

        public static bool IsContextDependent(string message)
        {
            var compact = Compact(message);
            if (compact.Length == 0) return true;
            if (ContextCue.IsMatch(compact))
                return !IsSelfContainedDemonstrativeQuestion(message);
            // Short elliptical fragments such as "K歌用" or "手机用" describe
            // only a feature/device dimension. They need the current product scope
            // and must not be treated as standalone FAQs just because a broad
            // capability regex recognizes one keyword.
            if (ContextFragmentUsage.IsMatch(compact)) return true;

            // Discourse-leading follow-ups are inherently contextual even when
            // history is unavailable. "Then, how much?" must not be learned or
            // answered as a standalone FAQ simply because no prior turn was loaded.
            if (Regex.IsMatch(compact, @"^(?:那|然后|还)", RegexOptions.IgnoreCase))
                return true;

            if (compact.Length <= 8)
            {
                // Shortness alone is not evidence of context dependence. Without a
                // recent concrete scope from this conversation, every recognized
                // semantic question can still stand alone.
                return !HasExplicitSemanticFrame(message);
            }
            return false;
        }

        internal static bool IsSelfContainedDemonstrativeQuestion(string message)
        {
            var compact = Compact(message);
            if (!ContextCue.IsMatch(compact) || !HasExplicitSemanticFrame(message)) return false;

            // A product ID or a named model/specification is an explicit scope.
            if (ExtractProductIds(message).Count > 0
                || ExtractNamedObjectReferences(message).Count > 0)
                return true;

            // In capability questions, the object after "supports/compatible with"
            // is the requested target (e.g. "this one supports mobile?"), not the
            // product being discussed. Only a concrete subject before that predicate
            // can make a demonstrative self-contained.
            var boundary = Regex.Match(compact,
                @"支持|兼容|适配|用于|适用于|能用|能不能|能否|可不可以|可以",
                RegexOptions.IgnoreCase);
            var subjectText = boundary.Success ? compact.Substring(0, boundary.Index) : compact;
            return HasExplicitConcreteSubject(subjectText);
        }

        public static bool IsHighRisk(string text)
        {
            return HighRisk.IsMatch(text ?? string.Empty);
        }

        public static bool IsApplicable(KnowledgeV2Record record, KnowledgeV2Query query, out string reason)
        {
            return IsApplicableCore(record, query, true, out reason);
        }

        // A manual-only record is not an automated answer source, but its
        // applicable contradictions still prohibit misleading automatic answers.
        internal static bool IsApplicableForConflict(KnowledgeV2Record record, KnowledgeV2Query query, out string reason)
        {
            return IsApplicableCore(record, query, false, out reason);
        }

        private static bool IsApplicableCore(KnowledgeV2Record record, KnowledgeV2Query query, bool forAutomaticUse, out string reason)
        {
            reason = string.Empty;
            if (record == null || query == null)
            {
                reason = "知识或查询为空";
                return false;
            }

            if (forAutomaticUse && !KnowledgeV2RecordPolicy.AllowsAutomaticUse(record, query, out reason)) return false;

            // ProductIds is a structured product scope as well as a recall key.
            // A buyer may identify a product by name without supplying its numeric ID,
            // so keep name-based retrieval available in that case. When the current
            // message does contain an explicit product ID, however, never let a record
            // bound to a different product answer or enter the approved context set.
            // Multi-product queries must be covered in full, not by a single shared ID.
            var recordProductIds = NormalizeProductIds(record.ProductIds);
            var queryProductIds = NormalizeProductIds(
                (query.Entities ?? new List<string>())
                    .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)));
            if (queryProductIds.Count > 1 && recordProductIds.Count == 0)
            {
                reason = "多商品问题缺少明确覆盖全部商品的知识范围";
                return false;
            }
            if (recordProductIds.Count > 0 && queryProductIds.Count > 0
                && !queryProductIds.All(queryId => recordProductIds.Any(id =>
                    string.Equals(id, queryId, StringComparison.OrdinalIgnoreCase))))
            {
                reason = "商品ID与当前问题中的商品不匹配";
                return false;
            }

            // Named model/specification attributes are first-class scope. A record
            // about model A cannot answer model B merely because the title/alias
            // similarity is high. Composite attributes (model + color + size) must
            // all be present in the buyer's current scope.
            var recordObjectScopeText = string.Join("；",
                new[] { record.Title, record.Answer }
                    .Concat(record.Entities ?? new List<string>())
                    .Concat(record.Conditions ?? new List<string>())
                    .Concat(record.RequiredContext ?? new List<string>())
                    .Concat(record.Exclusions ?? new List<string>()));
            var recordObjectRefs = new HashSet<string>(
                ExtractNamedObjectReferences(recordObjectScopeText), StringComparer.OrdinalIgnoreCase);
            var queryObjectRefs = new HashSet<string>(
                (query.ObjectReferences ?? new List<string>())
                    .Concat(ExtractNamedObjectReferences(query.Original)),
                StringComparer.OrdinalIgnoreCase);
            if (recordObjectRefs.Count > 0)
            {
                if (queryObjectRefs.Count == 0
                    || recordObjectRefs.Any(x => !queryObjectRefs.Contains(x)))
                {
                    reason = "当前问题缺少知识所要求的明确型号/规格/颜色对象范围";
                    return false;
                }
            }
            var queryObjectGroups = queryObjectRefs.GroupBy(x => x.Split(':')[0],
                StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
            foreach (var group in queryObjectGroups)
            {
                var recordValues = new HashSet<string>(recordObjectRefs.Where(x =>
                    string.Equals(x.Split(':')[0], group.Key, StringComparison.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase);
                var answerObjectRefs = new HashSet<string>(
                    ExtractNamedObjectReferences(record.Answer), StringComparer.OrdinalIgnoreCase);
                if (recordValues.Count != group.Count()
                    || !group.All(recordValues.Contains)
                    || (!group.All(answerObjectRefs.Contains)
                        && !HasCollectiveConversationFactScope(record.Answer)))
                {
                    reason = "一个知识候选没有逐项覆盖当前问题中的全部同类型号/规格对象";
                    return false;
                }
            }

            // Commerce scenario keys are atomic evidence, not natural-language keywords.
            // Evaluate all of them before bounded text matching (including late list entries).
            var scopeExclusions = CommerceScopes(record.Exclusions);
            var scopeRequirements = CommerceScopes(record.RequiredContext);
            var scopeConditions = CommerceScopes(record.Conditions);
            if (scopeRequirements.Concat(scopeConditions).Concat(scopeExclusions).Any()
                && string.IsNullOrWhiteSpace(query.VerifiedCommerceScope))
            {
                reason = "缺少已核验的电商场景证据";
                return false;
            }
            if (scopeExclusions.Any(x => ScopeTermMatches(x, query))
                || scopeRequirements.Any(x => !ScopeTermMatches(x, query))
                || (scopeConditions.Count > 0 && !scopeConditions.Any(x => ScopeTermMatches(x, query))))
            {
                reason = "电商场景键不匹配或命中排除条件";
                return false;
            }

            var exclusions = NormalizeScopeTerms(record.Exclusions);
            var excluded = exclusions.FirstOrDefault(x => ScopeTermMatches(x, query));
            if (!string.IsNullOrWhiteSpace(excluded))
            {
                reason = "命中排除条件：" + excluded;
                return false;
            }

            // Typed business-evidence requirements are evaluated by the dedicated
            // conditional-advice gate, which has access to authoritative order and image
            // ledgers. They must not be treated as buyer-authored text terms here.
            var allRequired = NormalizeScopeTerms(record.RequiredContext);
            var evidenceRequirements = allRequired
                .Where(ConditionalBusinessAdviceService.IsEvidenceRequirement)
                .ToList();
            var isConditionalAfterSale = string.Equals(record.Type, "after_sale", StringComparison.OrdinalIgnoreCase)
                && string.Equals(record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase);
            if (evidenceRequirements.Count > 0 && !isConditionalAfterSale)
            {
                reason = "当前知识类型不支持专用业务证据条件";
                return false;
            }
            var required = allRequired
                .Where(x => !ConditionalBusinessAdviceService.IsEvidenceRequirement(x))
                .ToList();
            var missing = required.FirstOrDefault(x => !ScopeTermMatches(x, query, true));
            if (!string.IsNullOrWhiteSpace(missing))
            {
                reason = "缺少必需上下文：" + missing;
                return false;
            }

            var conditions = NormalizeScopeTerms(record.Conditions).Where(x => !IsCommerceScope(x)).ToList();
            if (conditions.Count > 0 && !conditions.Any(x => ScopeTermMatches(x, query, true)))
            {
                reason = "当前消息不满足适用条件";
                return false;
            }

            return true;
        }

        public static string FactKey(KnowledgeV2Record record)
        {
            if (record == null) return string.Empty;
            var subject = Compact(record.Subject);
            if (subject.Length == 0) subject = Compact(record.Title);
            var predicate = NormalizePredicate(record.Predicate);
            var intent = NormalizeIntent(record.Intent);
            var products = Signature(record.ProductIds, int.MaxValue, true);
            var entities = Signature(
                (record.Entities ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x)
                        && !x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)),
                24,
                false);
            var conditions = Signature(record.Conditions, int.MaxValue, false);
            var required = Signature(record.RequiredContext, int.MaxValue, false);
            var exclusions = Signature(record.Exclusions, int.MaxValue, false);
            return subject + "|" + predicate + "|" + intent
                + "|p=" + products
                + "|e=" + entities
                + "|c=" + conditions
                + "|r=" + required
                + "|x=" + exclusions;
        }

        internal static bool ProductScopesOverlap(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var a = NormalizeProductIds(left.ProductIds);
            var b = NormalizeProductIds(right.ProductIds);
            return a.Count == 0 || b.Count == 0
                || a.Intersect(b, StringComparer.OrdinalIgnoreCase).Any();
        }

        // A proof of disjointness uses only necessary, explicitly modeled
        // constraints. Unknown/unsupported constraints are over-approximated:
        // failure to prove disjointness must not hide a potential conflict.
        internal static bool AreConditionScopesProvablyDisjoint(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var constraints = new List<string>();
            foreach (var record in new[] { left, right })
            {
                foreach (var term in NormalizeScopeTerms(record.RequiredContext))
                {
                    var expression = CompileOverlapCondition(term);
                    if (expression != null) constraints.Add("(" + expression + ")");
                }
                foreach (var term in NormalizeScopeTerms(record.Exclusions))
                {
                    var expression = CompileOverlapCondition(term);
                    if (expression != null) constraints.Add("!(" + expression + ")");
                }
                var alternatives = NormalizeScopeTerms(record.Conditions);
                var compiled = alternatives.Select(CompileOverlapCondition).ToList();
                if (compiled.Count > 0 && compiled.All(x => x != null))
                    constraints.Add("(" + string.Join(" || ", compiled.Select(x => "(" + x + ")")) + ")");
            }
            if (constraints.Count < 2 || constraints.Count > 12) return false;
            var combined = string.Join(" && ", constraints);
            if (combined.Length > 1024) return false;
            var atoms = Regex.Split(combined, @"(&&|\|\||!(?!=)|\(|\))")
                .Select(x => x.Trim()).Where(x => x.Length > 0 && x != "&&" && x != "||" && x != "!"
                    && x != "(" && x != ")").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Bound exponential enumeration; no proof is preferable to
            // inventing a result for a complex condition.
            if (atoms.Count == 0 || atoms.Count > 7) return false;
            var assignment = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            for (var mask = 0; mask < (1 << atoms.Count); mask++)
            {
                for (var i = 0; i < atoms.Count; i++) assignment[atoms[i]] = (mask & (1 << i)) != 0;
                var evaluated = new ScopeExpressionParser(combined, null, atom =>
                {
                    bool value;
                    return assignment.TryGetValue(atom, out value) ? (bool?)value : null;
                }).Evaluate();
                if (!evaluated.HasValue) return false;
                if (evaluated.Value && NumericOverlapAssignmentPossible(assignment)) return false;
            }
            return true;
        }

        // Equivalence is stronger than non-disjointness. Require all terms to
        // be understood, and compare three-valued results (including unknown).
        // A proof is advisory; source records and revision identities stay intact.
        internal static bool AreConditionScopesProvablyEquivalent(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var a = CompileCompleteScope(left);
            var b = CompileCompleteScope(right);
            if (a == null || b == null) return false;
            // The empty scope is always applicable. Use a constant resolver
            // rather than introducing a business fact named "true".
            var atoms = Regex.Split(a + " && " + b, @"(&&|\|\||!(?!=)|\(|\))")
                .Select(x => x.Trim()).Where(x => x.Length > 0 && x != "&&" && x != "||"
                    && x != "!" && x != "(" && x != ")")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (atoms.Count > 7) return false;
            // Comparisons of the same exact owner, label and unit read the same
            // scalar. Missing/conflicted evidence makes ALL those comparisons
            // unknown, not an arbitrary subset of them.
            var scalarGroups = atoms.Select(atom => new { Atom = atom, Match = ProofNumericAtom.Match(atom) })
                .Where(x => x.Match.Success)
                .GroupBy(x => NumericProofGroup(x.Match), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Select(x => x.Atom).ToList()).ToList();
            decimal parsedTarget;
            if (atoms.Select(x => ProofNumericAtom.Match(x)).Where(x => x.Success)
                .Any(x => !decimal.TryParse(x.Groups["value"].Value, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out parsedTarget))) return false;
            var cases = 1;
            for (var i = 0; i < atoms.Count; i++) cases *= 3;
            var assignment = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            for (var mask = 0; mask < cases; mask++)
            {
                var digits = mask;
                foreach (var atom in atoms)
                {
                    var digit = digits % 3;
                    digits /= 3;
                    assignment[atom] = digit == 0 ? (bool?)null : digit == 1;
                }
                if (scalarGroups.Any(group => group.Any(x => assignment[x].HasValue)
                    && group.Any(x => !assignment[x].HasValue))) continue;
                var known = assignment.Where(x => x.Value.HasValue)
                    .ToDictionary(x => x.Key, x => x.Value.Value, StringComparer.OrdinalIgnoreCase);
                if (!NumericOverlapAssignmentPossible(known)) continue;
                Func<string, bool?> resolve = atom =>
                {
                    bool? value;
                    return assignment.TryGetValue(atom, out value) ? value : null;
                };
                var av = a.Length == 0 ? (bool?)true : new ScopeExpressionParser(a, null, resolve).Evaluate();
                var bv = b.Length == 0 ? (bool?)true : new ScopeExpressionParser(b, null, resolve).Evaluate();
                if (av != bv) return false;
            }
            return true;
        }

        private static string CompileCompleteScope(KnowledgeV2Record record)
        {
            var parts = new List<string>();
            foreach (var term in NormalizeScopeTerms(record.RequiredContext))
            {
                var expression = CompileOverlapCondition(term);
                if (expression == null || !new ScopeExpressionParser(expression, null, x => true).Evaluate().HasValue)
                    return null;
                parts.Add("(" + expression + ")");
            }
            foreach (var term in NormalizeScopeTerms(record.Exclusions))
            {
                var expression = CompileOverlapCondition(term);
                if (expression == null || !new ScopeExpressionParser(expression, null, x => true).Evaluate().HasValue)
                    return null;
                parts.Add("!(" + expression + ")");
            }
            var alternatives = NormalizeScopeTerms(record.Conditions).Select(CompileOverlapCondition).ToList();
            if (alternatives.Any(x => x == null
                || !new ScopeExpressionParser(x, null, y => true).Evaluate().HasValue)) return null;
            if (alternatives.Count > 0)
                parts.Add("(" + string.Join(" || ", alternatives.Select(x => "(" + x + ")")) + ")");
            var combined = string.Join(" && ", parts);
            return combined.Length > 1024 || parts.Count > 12
                || (combined.Length > 0 && !new ScopeExpressionParser(combined, null, x => true).Evaluate().HasValue)
                ? null : combined;
        }

        // Narrow, lossless conditional learning grammar. Only an explicit
        // "仅当 <known condition> 时，<one consequent>" may be auto-published.
        // The original human reply stays intact; the compiled requirement
        // prevents its consequence from being used outside its actual scope.
        internal static bool TryCompileVerifiedConditionalReply(string answer,
            out string requiredCondition, out string consequent)
        {
            requiredCondition = null;
            consequent = null;
            var source = (answer ?? "").Trim();
            if (source.Length > 900) return false;
            var branches = Regex.Split(source, @"[；;]").Select(x => x.Trim()).ToList();
            if (branches.Count == 0 || branches.Count > 3 || branches.Any(x => x.Length == 0)) return false;
            var compiledBranches = new List<string>();
            string shared = null;
            foreach (var branch in branches)
            {
                var match = Regex.Match(branch,
                    @"^仅当(?<condition>[^。；;！？!?\r\n]{2,160}?)时[，,]\s*(?<answer>[^，,。；;！？!?\r\n]{2,240})[。！!]?$");
                if (!match.Success) return false;
                var condition = match.Groups["condition"].Value.Trim();
                var conclusion = match.Groups["answer"].Value.Trim();
                if (ExtractProductIds(condition).Count != 0 || ExtractNamedObjectReferences(condition).Count != 0
                    || Regex.IsMatch(condition, @"除非|否则")
                    || IsUnsafeNaturalCondition(conclusion) || Regex.IsMatch(conclusion,
                        @"如果|仅当|除非|只有|否则|仅限|或者|但|才会|才可以|需要确认|不确定")) return false;
                // Use only the natural-language compiler's recognized tokens.
                // Do not accept arbitrary raw expr/syn text as learned evidence.
                var compiled = TryExtractNaturalConditionExpression(condition);
                if (string.IsNullOrWhiteSpace(compiled) || compiled.Length > 300
                    || CompileOverlapCondition("expr:" + compiled) == null) return false;
                var atoms = Regex.Split(compiled, @"(&&|\|\||!(?!=)|\(|\))")
                    .Select(x => x.Trim()).Where(x => x.Length > 0 && x != "&&" && x != "||"
                        && x != "!" && x != "(" && x != ")").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (atoms.Count == 0 || atoms.Count > 4 || atoms.Any(x => !Regex.IsMatch(x,
                    @"^(?:syn:[^!()&|:]+|[\p{L}\p{N}_]{1,40}(?:>=|<=|==|!=|>|<)\d+(?:\.\d+)?[\p{L}%]{1,12})$"))
                    || !new ScopeExpressionParser(compiled, null, x => true).Evaluate().HasValue) return false;
                if (shared != null && !string.Equals(shared, conclusion, StringComparison.Ordinal)) return false;
                shared = conclusion;
                compiledBranches.Add(compiled);
            }
            // All branches must share the exact same human consequent. Distinct
            // outcomes require separate provenance-bound records, not a pooled OR.
            requiredCondition = "expr:" + (compiledBranches.Count == 1 ? compiledBranches[0]
                : string.Join(" || ", compiledBranches.Select(x => "(" + x + ")")));
            consequent = shared;
            return requiredCondition.Length <= 1024;
        }

        // For distinct outcomes, prove pairwise disjoint applicability before
        // publishing any branch. Never guess an else rule or priority.
        internal static List<Tuple<string, string, string>> SplitVerifiedConditionalOutcomes(string answer)
        {
            var source = (answer ?? "").Trim();
            var parts = Regex.Split(source, @"[；;]").Select(x => x.Trim()).ToList();
            if (source.Length > 900 || parts.Count < 2 || parts.Count > 3) return null;
            var result = new List<Tuple<string, string, string>>();
            foreach (var part in parts)
            {
                string condition, consequent;
                if (!TryCompileVerifiedConditionalReply(part, out condition, out consequent)) return null;
                result.Add(Tuple.Create(part, condition, consequent));
            }
            if (result.Select(x => x.Item3).Distinct(StringComparer.Ordinal).Count() < 2) return null;
            for (var i = 0; i < result.Count; i++)
            for (var j = i + 1; j < result.Count; j++)
            {
                var left = new KnowledgeV2Record { RequiredContext = new List<string> { result[i].Item2 } };
                var right = new KnowledgeV2Record { RequiredContext = new List<string> { result[j].Item2 } };
                if (!AreConditionScopesProvablyDisjoint(left, right)) return null;
            }
            return result;
        }

        private static string CompileOverlapCondition(string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return null;
            term = term.Trim();
            // Only exact numeric predicates and explicit canonical synonyms
            // have a shared truth semantics across required/excluded fields.
            var expression = term.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)
                ? term.Substring(5) : TryExtractNaturalConditionExpression(term) ?? term;
            var atoms = Regex.Split(expression, @"(&&|\|\||!(?!=)|\(|\))")
                .Select(x => x.Trim()).Where(x => x.Length > 0 && x != "&&" && x != "||" && x != "!"
                    && x != "(" && x != ")").ToList();
            if (atoms.Count == 0 || atoms.Any(x => !Regex.IsMatch(x,
                @"^(?:on:\d{8,20}:)?(?:syn:[^!()&|:]+|[\p{L}\p{N}_]{1,40}(?:>=|<=|==|!=|>|<|≥|≤)[+-]?\d+(?:\.\d+)?[\p{L}%]{0,12})$")))
                return null;
            return expression;
        }

        private static readonly Regex ProofNumericAtom = new Regex(
            @"^(?<owner>on:\d{8,20}:)?(?<label>[\p{L}\p{N}_]{1,40})(?<op>>=|<=|==|!=|>|<|≥|≤)(?<value>[+-]?\d+(?:\.\d+)?)(?<unit>[\p{L}%]{0,12})$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string NumericProofGroup(Match match)
        {
            return match.Groups["owner"].Value + "|" + match.Groups["label"].Value + "|" + match.Groups["unit"].Value;
        }

        private static bool NumericOverlapAssignmentPossible(IDictionary<string, bool> assignment)
        {
            // A scalar's value can occur at a threshold, between adjacent
            // thresholds, or outside them. Represent intervals symbolically
            // by ranks to avoid decimal overflow/rounding.
            var groups = assignment.Select(pair => new
            {
                pair.Value,
                Match = ProofNumericAtom.Match(pair.Key)
            }).Where(x => x.Match.Success).GroupBy(x => NumericProofGroup(x.Match), StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var terms = new List<Tuple<decimal, string, bool>>();
                foreach (var entry in group)
                {
                    decimal value;
                    if (!decimal.TryParse(entry.Match.Groups["value"].Value, NumberStyles.Number,
                        CultureInfo.InvariantCulture, out value)) return true;
                    terms.Add(Tuple.Create(value, entry.Match.Groups["op"].Value, entry.Value));
                }
                var bounds = terms.Select(x => x.Item1).Distinct().OrderBy(x => x).ToList();
                var possible = false;
                for (var rank = 0; rank <= bounds.Count * 2; rank++)
                {
                    if (terms.All(t =>
                    {
                        var cmp = rank.CompareTo(bounds.IndexOf(t.Item1) * 2 + 1);
                        bool actual;
                        switch (t.Item2)
                        {
                            case ">=": case "≥": actual = cmp >= 0; break;
                            case "<=": case "≤": actual = cmp <= 0; break;
                            case ">": actual = cmp > 0; break;
                            case "<": actual = cmp < 0; break;
                            case "!=": actual = cmp != 0; break;
                            default: actual = cmp == 0; break;
                        }
                        return actual == t.Item3;
                    })) { possible = true; break; }
                }
                if (!possible) return false;
            }
            return true;
        }

        internal static List<string> NormalizeProductIds(IEnumerable<string> values)
        {
            return (values ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Select(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)
                    ? x.Substring("product:".Length).Trim()
                    : x)
                .Select(Compact)
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> NormalizeScopeTerms(IEnumerable<string> terms)
        {
            return (terms ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal static bool IsCommerceScope(string term)
        {
            return (term ?? string.Empty).Trim().StartsWith("commerce_scope", StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> CommerceScopes(IEnumerable<string> terms)
        {
            return (terms ?? Enumerable.Empty<string>()).Where(IsCommerceScope)
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Bounded natural-language condition compiler. It deliberately handles
        // explicit declarative predicates, numeric thresholds and conjunctions;
        // causal/hypothetical prose is never converted into a fact expression.
        internal static string TryExtractNaturalConditionExpression(string condition)
        {
            var source = (condition ?? string.Empty).Trim();
            if (source.Length < 2 || source.Length > 300
                || source.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(source, @"^(?:intent|predicate|subject|entity|product|syn|on|commerce_scope)[:=]", RegexOptions.IgnoreCase)
                || IsUnsafeNaturalCondition(source)) return null;

            source = Regex.Replace(source,
                @"^(?:适用条件(?:为|是)?|必要条件(?:为|是)?|条件(?:为|是)?|用户需要|买家需要|买家必须|用户必须|必须满足|必须|仅限于|仅限|只有|当且仅当)\s*",
                string.Empty, RegexOptions.IgnoreCase).Trim();
            source = Regex.Replace(source, @"(?:才能使用|才可以使用|才可使用|方可使用|即可使用|方可|才可以|才能)$", string.Empty).Trim();
            if (source.Length < 2) return null;

            // A single explicit exception has lower precedence than the entire
            // eligibility expression. Unknown exceptions do not authorize a reply.
            var exception = Regex.Match(source, @"^(?<base>.+?)[，,；;]\s*(?:但不包括|但排除|除非|除外条件[:：])\s*(?<deny>.+)$");
            if (exception.Success)
            {
                var eligible = TryExtractNaturalConditionExpression(exception.Groups["base"].Value);
                var deny = TryExtractNaturalConditionExpression(exception.Groups["deny"].Value);
                return string.IsNullOrWhiteSpace(eligible) || string.IsNullOrWhiteSpace(deny)
                    || Regex.IsMatch(exception.Groups["deny"].Value, @"除非|但不包括|但排除|除外条件")
                    ? null : "(" + eligible + ") && !(" + deny + ")";
            }
            if (Regex.IsMatch(source, @"除非|但不包括|但排除|除外条件|否则")) return null;

            // Chinese punctuation followed by an explicit conjunction is one
            // separator, not two adjacent binary operators.
            source = Regex.Replace(source, @"[，,；;]\s*(?=同时满足|并且|而且|以及|同时|且|或者|或)", "");

            // Parenthesized natural expressions preserve explicit grouping.
            // Do not silently drop an unmatched bracket or guess an operator.
            if (source.IndexOfAny(new[] { '(', ')', '（', '）' }) >= 0)
                return CompileGroupedNaturalCondition(source);

            // In condition fields, explicit comma/semicolon-separated clauses
            // are conjunctive. Keep numeric thousands separators intact.
            var pieces = Regex.Split(source,
                @"(同时满足|并且|而且|以及|同时|且|或者|或|(?<!\d)[，,；;]|[，,；;](?!\d))");
            if (pieces.Length == 0 || pieces.Length > 15) return null;
            var output = new List<string>();
            string pendingOperator = null;
            foreach (var raw in pieces)
            {
                var part = (raw ?? string.Empty).Trim();
                if (part.Length == 0) continue;
                if (part == "同时满足" || part == "并且" || part == "而且" || part == "以及"
                    || part == "同时" || part == "且" || part == "，" || part == "," || part == "；" || part == ";")
                {
                    if (output.Count == 0 || pendingOperator != null) return null;
                    pendingOperator = "&&";
                    continue;
                }
                if (part == "或者" || part == "或")
                {
                    if (output.Count == 0 || pendingOperator != null) return null;
                    pendingOperator = "||";
                    continue;
                }

                var ids = ExtractProductIds(part);
                if (ids.Count > 1 && !HasCollectiveConversationFactScope(part)) return null;
                var clean = Regex.Replace(part,
                    @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}",
                    string.Empty).Trim();
                var objectAtom = TryCompileNaturalObjectAtom(clean);
                // Object selectors currently prove a single product context.
                // Do not wrap them in an unsupported nested product selector.
                if (objectAtom != null && ids.Count > 0) return null;
                var atom = objectAtom ?? NormalizeNaturalConditionAtom(clean);
                if (string.IsNullOrWhiteSpace(atom)) return null;
                if (ids.Count > 0)
                {
                    var negative = atom.StartsWith("!", StringComparison.Ordinal);
                    var inner = negative ? atom.Substring(1) : atom;
                    var scopedAtoms = ids.Select(id => (negative ? "!" : "") + "on:" + id + ":" + inner);
                    atom = ids.Count > 1 ? "(" + string.Join(" && ", scopedAtoms) + ")" : scopedAtoms.First();
                }

                if (output.Count > 0)
                {
                    if (pendingOperator == null) return null;
                    output.Add(pendingOperator);
                    pendingOperator = null;
                }
                output.Add(atom);
            }
            if (output.Count == 0 || pendingOperator != null) return null;
            return string.Join(" ", output);
        }

        private static string CompileGroupedNaturalCondition(string source)
        {
            var parts = Regex.Split(source.Replace('（', '(').Replace('）', ')'),
                @"(\(|\)|同时满足|并且|而且|以及|同时|且|或者|或|(?<!\d)[，,；;]|[，,；;](?!\d))")
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (parts.Count > 48) return null;
            var output = new List<string>();
            var depth = 0;
            var needOperand = true;
            foreach (var part in parts)
            {
                if (part == "(")
                {
                    if (!needOperand || ++depth > 8) return null;
                    output.Add("(");
                }
                else if (part == ")")
                {
                    if (needOperand || --depth < 0) return null;
                    output.Add(")");
                }
                else if (Regex.IsMatch(part, @"^(?:同时满足|并且|而且|以及|同时|且|或者|或|[，,；;])$"))
                {
                    if (needOperand) return null;
                    output.Add(part == "或" || part == "或者" ? "||" : "&&");
                    needOperand = true;
                }
                else
                {
                    if (!needOperand) return null;
                    var atom = TryExtractNaturalConditionExpression(part);
                    if (string.IsNullOrWhiteSpace(atom)) return null;
                    output.Add(atom);
                    needOperand = false;
                }
            }
            return depth == 0 && !needOperand ? string.Join(" ", output) : null;
        }

        private static string TryCompileNaturalObjectAtom(string source)
        {
            // Explicit object names and property labels are required. Never
            // infer object ownership from pronouns or positional word order.
            List<string> from, to;
            bool depends;
            if (TryParseExplicitDependency(source, out from, out to, out depends))
                return (depends ? "" : "!") + "orel:" + CanonicalRelationObject(from)
                    + ":depends:" + CanonicalRelationObject(to);
            var property = Regex.Match(source ?? "",
                @"^(?<owner>.+?)\s*属性[:：]\s*(?<key>[\p{L}]{1,24})\s*(?<op>不等于|不是|等于|为|是|[=＝])\s*(?<value>[\p{L}\p{N}_-]{1,40})$");
            if (!property.Success) return null;
            var owner = property.Groups["owner"].Value;
            var refs = ExtractNamedObjectReferences(owner);
            if (refs.Count == 0 || refs.Count > 5 || HasMultipleObjectValuesPerKind(refs)
                || NamedObjectReference.Replace(owner, "").Trim().Length != 0
                || Regex.IsMatch(property.Groups["key"].Value, @"账号|账户|密码|手机号|身份证|姓名|地址|订单|电话|邮箱|支付|银行卡"))
                return null;
            var negative = property.Groups["op"].Value == "不等于" || property.Groups["op"].Value == "不是";
            return "of:" + CanonicalRelationObject(refs) + ":prop:" + property.Groups["key"].Value
                + (negative ? "!=" : "==") + property.Groups["value"].Value.ToLowerInvariant();
        }

        private static bool IsUnsafeNaturalCondition(string value)
        {
            return Regex.IsMatch(value ?? string.Empty,
                @"如果|假如|假设|假定|万一|倘若|假若|因为|由于|所以|因此|导致|意味着|推断|推测|应该|可能|也许|或许|听说|据说|朋友说|别人说|不确定|不知道|计划|打算|希望|想要|准备",
                RegexOptions.IgnoreCase);
        }

        private static string NormalizeNaturalConditionAtom(string value)
        {
            var atom = Regex.Replace(value ?? string.Empty, @"\s+", string.Empty).Trim();
            atom = atom.Trim('、', '，', ',', ';', '；', '。');
            atom = Regex.Replace(atom, @"^(?:当前买家|当前用户|买家|用户|客户|订单|该用户|此用户)+", string.Empty);
            atom = Regex.Replace(atom, @"^(?:需要|必须|先|已经要求|已要求|和|与|以及|并且|同时|都|均|全部|各自)+", string.Empty);
            atom = Regex.Replace(atom, @"(?:的情况下|的前提下|时|情况下)$", string.Empty);
            if (atom.Length < 2 || atom.Length > 100 || IsUnsafeNaturalCondition(atom)) return null;

            var numeric = Regex.Match(atom,
                @"^(?<label>购买数量|订单金额|会员等级|年龄|数量|件数|购买次数|次数|人数|等级|余额|价格|售价|金额|积分|版本|注册时长|注册天数|会员时长|会员天数|账号时长|账号天数|累计消费|累计充值|累计购买金额)\s*(?<op>不少于|至少|不低于|大于|超过|高于|不超过|至多|最多|不多于|低于|小于|少于|等于|达到|满)\s*(?<value>[+-]?\d+(?:\.\d+)?)\s*(?<unit>工作日|个月|分钟|小时|天|日|月|年|岁|件|个|台|张|份|套|元|级|次|人|积分|GB|TB|%)?$",
                RegexOptions.IgnoreCase);
            if (!numeric.Success)
                numeric = Regex.Match(atom,
                    @"^(?<op>不少于|至少|不低于|大于|超过|高于|不超过|至多|最多|不多于|低于|小于|少于|等于|达到|满)\s*(?<value>[+-]?\d+(?:\.\d+)?)\s*(?<unit>工作日|个月|分钟|小时|天|日|月|年|岁|件|个|台|张|份|套|元|级|次|人|积分|GB|TB|%)$",
                    RegexOptions.IgnoreCase);
            if (!numeric.Success)
                numeric = Regex.Match(atom,
                    @"^(?<label>注册|会员|入会|账号)(?:时间|时长|天数)?(?<op>不少于|至少|不低于|大于|超过|高于|不超过|至多|最多|不多于|低于|小于|少于|等于|达到|满)(?<value>[+-]?\d+(?:\.\d+)?)(?<unit>工作日|个月|分钟|小时|天|日|月|年)$",
                    RegexOptions.IgnoreCase);
            if (numeric.Success)
            {
                var label = numeric.Groups["label"].Value;
                var unit = numeric.Groups["unit"].Value;
                var op = numeric.Groups["op"].Value;
                if (label == "购买数量" || label == "件数") label = "数量";
                if (label == "订单金额") label = "金额";
                if (label == "售价") label = "价格";
                if (label == "会员等级") label = "等级";
                if (label == "购买次数") label = "次数";
                if (label == "注册天数" || label == "注册") label = "注册时长";
                if (label == "会员天数" || label == "会员" || label == "入会") label = "会员时长";
                if (label == "账号天数" || label == "账号") label = "账号时长";
                if (label.Length == 0)
                {
                    label = unit == "岁" ? "年龄"
                        : unit == "元" ? "金额"
                        : unit == "级" ? "等级"
                        : unit == "次" ? "次数"
                        : unit == "积分" ? "积分"
                        : (unit == "件" || unit == "个" || unit == "台" || unit == "张" || unit == "份" || unit == "套") ? "数量"
                        : string.Empty;
                }
                if (label.Length == 0 || (label == "数量" && unit.Length == 0)) return null;
                if (unit.Length == 0)
                    unit = label == "年龄" ? "岁"
                        : (label == "金额" || label == "余额" || label == "价格") ? "元"
                        : label == "等级" ? "级"
                        : label == "次数" ? "次"
                        : label == "人数" ? "人" : string.Empty;
                var symbol = Regex.IsMatch(op, @"^(不少于|至少|不低于|达到|满)$") ? ">="
                    : Regex.IsMatch(op, @"^(大于|超过|高于)$") ? ">"
                    : Regex.IsMatch(op, @"^(不超过|至多|最多|不多于)$") ? "<="
                    : Regex.IsMatch(op, @"^(低于|小于|少于)$") ? "<"
                    : "==";
                return label + symbol + numeric.Groups["value"].Value + unit;
            }

            if (Regex.IsMatch(atom, @"^(?:非会员|不是会员|并非会员|不属于会员|没有会员|未成为会员)$"))
                return "!syn:会员/会员用户";
            if (Regex.IsMatch(atom, @"^(?:会员|会员用户|是会员)$"))
                return "syn:会员/会员用户";
            if (Regex.IsMatch(atom, @"^(?:未付款|未支付|没有付款|尚未付款|尚未支付|未付)$"))
                return "!syn:付款成功/已付款/已支付/已付/付款/支付";
            if (Regex.IsMatch(atom, @"^(?:已付款|付款成功|已支付|已付|支付成功)$"))
                return "syn:付款成功/已付款/已支付/已付/支付成功/付款/支付";
            if (Regex.IsMatch(atom, @"^(?:未开通|未激活|未启用|尚未开通|尚未激活|没有开通|未开通会员|会员未开通)$"))
                return "!syn:已开通/已激活/已启用/开通成功/激活成功/开通/激活/启用";
            if (Regex.IsMatch(atom, @"^(?:(?:会员)?(?:已开通|已激活|已启用|开通成功|激活成功)(?:会员)?)$"))
                return "syn:已开通/已激活/已启用/开通成功/激活成功/开通/激活/启用";
            if (Regex.IsMatch(atom, @"^(?:未绑定|已解绑|没有绑定|尚未绑定)$"))
                return "!syn:已绑定/绑定成功/已关联/绑定";
            if (Regex.IsMatch(atom, @"^(?:已绑定|绑定成功|已关联)$"))
                return "syn:已绑定/绑定成功/已关联/绑定";
            if (Regex.IsMatch(atom, @"^(?:未登录|没有登录|尚未登录|已登出)$"))
                return "!syn:已登录/登录成功/已登入/登录";
            if (Regex.IsMatch(atom, @"^(?:已登录|登录成功|已登入)$"))
                return "syn:已登录/登录成功/已登入/登录";
            if (Regex.IsMatch(atom, @"^(?:不支持|不兼容|不适配|不能使用|不能用|不可用)$"))
                return "!syn:支持/兼容/适配/可以使用/能用/可用";
            if (Regex.IsMatch(atom, @"^(?:支持|兼容|适配|可以使用|能用|可用)$"))
                return "syn:支持/兼容/适配/可以使用/能用/可用";
            if (Regex.IsMatch(atom, @"^(?:缺货|售罄|无库存)$"))
                return "syn:缺货/售罄/无库存";
            if (Regex.IsMatch(atom, @"^(?:有货|现货|库存充足)$"))
                return "syn:有货/现货/库存充足";
            if (Regex.IsMatch(atom, @"^(?:未退款|尚未退款|没有退款|未退回)$"))
                return "!syn:已退款/退款成功/已退回/退款/退回";
            if (Regex.IsMatch(atom, @"^(?:已退款|退款成功|已退回)$"))
                return "syn:已退款/退款成功/已退回/退款/退回";
            if (Regex.IsMatch(atom, @"^(?:未发货|尚未发货|没有发货|未配送)$"))
                return "!syn:已发货/发货成功/已配送/发货/配送";
            if (Regex.IsMatch(atom, @"^(?:已发货|发货成功|已配送)$"))
                return "syn:已发货/发货成功/已配送/发货/配送";
            if (Regex.IsMatch(atom, @"^(?:未到账|尚未到账|没有到账)$"))
                return "!syn:已到账/到账成功/到账/入账";
            if (Regex.IsMatch(atom, @"^(?:已到账|到账成功|已入账)$"))
                return "syn:已到账/到账成功/到账/入账";
            if (Regex.IsMatch(atom, @"^(?:未过期|尚未过期|仍有效|没有过期)$"))
                return "!syn:已过期/已失效/已到期/过期/失效";
            if (Regex.IsMatch(atom, @"^(?:已过期|已失效|已到期)$"))
                return "syn:已过期/已失效/已到期/过期/失效";
            if (Regex.IsMatch(atom, @"^(?:未完成|尚未完成|没有完成)$"))
                return "!syn:已完成/完成成功/完成";
            if (Regex.IsMatch(atom, @"^(?:已完成|完成成功)$"))
                return "syn:已完成/完成成功/完成";
            if (Regex.IsMatch(atom, @"^(?:已取消|已撤销|订单关闭|已关闭订单)$"))
                return "syn:已取消/已撤销/订单关闭/取消/撤销/关闭";
            if (Regex.IsMatch(atom, @"^(?:未取消|未撤销|订单未关闭|未关闭订单)$"))
                return "!syn:已取消/已撤销/订单关闭/取消/撤销/关闭";
            return atom;
        }

        // Explicit, bounded condition grammar. Existing flat lists keep their
        // OR (Conditions) / AND (RequiredContext) / deny (Exclusions) semantics.
        // Unknown is not false, so "!X" requires explicit evidence of absence.
        private sealed class ScopeExpressionParser
        {
            private readonly string[] tokens;
            private readonly KnowledgeV2Query query;
            private readonly Func<string, bool?> resolveAtom;
            private int pos;
            private bool invalid;

            public ScopeExpressionParser(string expression, KnowledgeV2Query value, Func<string, bool?> resolver = null)
            {
                query = value;
                resolveAtom = resolver;
                if (expression.Length > 1024) { tokens = new string[0]; invalid = true; return; }
                expression = expression.Trim();
                // Only normalize explicit conjunction syntax, not arbitrary
                // substrings of business names or inferred causal consequences.
                expression = Regex.Replace(expression, @"^(?:同时满足|必须满足|仅当|仅限于)\s*[:：]?\s*", string.Empty);
                tokens = Regex.Split(expression.Replace('（', '(').Replace('）', ')'), @"(&&|\|\||!(?!=)|\(|\)|并且|而且|以及|或者|\s且\s|\s或\s)")
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (tokens.Length > 64) invalid = true;
            }

            public bool? Evaluate()
            {
                if (invalid) return null;
                var result = Or(0);
                return invalid || pos != tokens.Length ? (bool?)null : result;
            }

            private bool Take(string token)
            {
                if (pos >= tokens.Length || tokens[pos] != token) return false;
                pos++;
                return true;
            }

            private bool? Or(int depth)
            {
                var left = And(depth);
                while (Take("||") || Take("或者") || Take("或"))
                {
                    var right = And(depth);
                    left = left == true || right == true ? true : left == false && right == false ? (bool?)false : null;
                }
                return left;
            }

            private bool? And(int depth)
            {
                var left = Unary(depth);
                while (Take("&&") || Take("并且") || Take("而且") || Take("以及") || Take("且"))
                {
                    var right = Unary(depth);
                    left = left == false || right == false ? false : left == true && right == true ? (bool?)true : null;
                }
                return left;
            }

            private bool? Unary(int depth)
            {
                if (depth > 16 || pos >= tokens.Length) { invalid = true; return null; }
                if (Take("!"))
                {
                    var inner = Unary(depth + 1);
                    return inner.HasValue ? (bool?)!inner.Value : null;
                }
                if (Take("("))
                {
                    var inner = Or(depth + 1);
                    if (!Take(")")) invalid = true;
                    return inner;
                }
                var atom = tokens[pos++];
                if (atom == ")" || atom == "&&" || atom == "||" || atom == "并且" || atom == "或者"
                    || atom == "而且" || atom == "以及" || atom == "且" || atom == "或"
                    || atom.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)
                    || ConditionalBusinessAdviceService.IsEvidenceRequirement(atom))
                { invalid = true; return null; }
                if (resolveAtom != null) return resolveAtom(atom);
                if (IsCommerceScope(atom))
                    return string.IsNullOrWhiteSpace(query.VerifiedCommerceScope) ? (bool?)null
                        : string.Equals(atom, query.VerifiedCommerceScope, StringComparison.OrdinalIgnoreCase);
                if (Regex.IsMatch(atom, @"^(?:intent|predicate|subject|entity|product)[:=]", RegexOptions.IgnoreCase))
                    return ScopeTermMatches(atom, query, true) ? (bool?)true : null;
                return EvaluateConditionAtom(query, atom);
            }
        }

        private static bool? EvaluateConditionAtom(KnowledgeV2Query query, string atom)
        {
            if (query == null) return null;
            atom = (atom ?? string.Empty).Trim();
            if (atom.Length == 0 || atom.Length > 256) return null;

            if (atom.StartsWith("cmp:", StringComparison.OrdinalIgnoreCase))
                return EvaluateProductComparison(query, atom);
            if (atom.StartsWith("ocmp:", StringComparison.OrdinalIgnoreCase))
                return EvaluateObjectComparison(query, atom);
            if (atom.StartsWith("of:", StringComparison.OrdinalIgnoreCase))
                return EvaluateObjectNumericCondition(query, atom);
            if (atom.StartsWith("opath:", StringComparison.OrdinalIgnoreCase))
                return EvaluateExplicitDependencyPath(query, atom);
            if (atom.StartsWith("orel:", StringComparison.OrdinalIgnoreCase)
                || atom.StartsWith("oprop:", StringComparison.OrdinalIgnoreCase))
                return EvaluateExplicitObjectRelation(query, atom);

            var originalAtom = atom;
            var requiredProductId = string.Empty;
            var scoped = Regex.Match(atom, @"^on:(?<id>\d{8,20}):(?<fact>.+)$", RegexOptions.IgnoreCase);
            if (scoped.Success)
            {
                requiredProductId = scoped.Groups["id"].Value;
                // An explicit product condition cannot be satisfied by buyer-level
                // facts when that product is absent from the current query scope.
                // Return unknown (not false) so exclusions also fail closed.
                if (query.ProductEvidenceConflict || !(query.Entities ?? new List<string>())
                    .Where(IsProductEntity).Select(x => x.Substring("product:".Length))
                    .Contains(requiredProductId, StringComparer.OrdinalIgnoreCase)) return null;
                atom = scoped.Groups["fact"].Value.Trim();
                if (atom.StartsWith("on:", StringComparison.OrdinalIgnoreCase)
                    || atom.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)) return null;
            }

            bool? numericResult;
            if (TryEvaluateNumericFactCondition(query, atom, requiredProductId, out numericResult))
                return numericResult;

            // Keep the original on:<productId>: wrapper for non-numeric
            // fallback evaluation; stripping it would pool another product's facts.
            return EvaluateConditionAtom(CombinedConditionEvidence(query), originalAtom);
        }

        // Explicit relation atom: cmp:<left product>:<subject>:<unit>:<op>:<right product>.
        // No inferred object, unit conversion, pooled text or cross-product value.
        private static bool? EvaluateProductComparison(KnowledgeV2Query query, string atom)
        {
            var match = Regex.Match(atom ?? string.Empty,
                @"^cmp:(?<left>\d{8,20}):(?<subject>[\p{L}\p{N}_]{1,40}):(?<unit>[\p{L}%]{1,12}):(?<op>>=|<=|==|!=|>|<):(?<right>\d{8,20})$",
                RegexOptions.IgnoreCase);
            if (!match.Success || query == null || query.ProductEvidenceConflict || query.ObjectEvidenceConflict)
                return null;
            var left = match.Groups["left"].Value;
            var right = match.Groups["right"].Value;
            if (left == right) return null;
            var products = NormalizeProductIds(query.Entities);
            if (!products.Contains(left, StringComparer.OrdinalIgnoreCase)
                || !products.Contains(right, StringComparer.OrdinalIgnoreCase)) return null;
            var subject = NormalizeConversationFactSubject(match.Groups["subject"].Value);
            var unit = match.Groups["unit"].Value;
            var objects = query.ObjectReferences ?? new List<string>();
            Func<string, decimal?> read = product =>
            {
                var facts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>())
                    .Where(f => f != null && string.Equals(f.ProductId, product, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(NormalizeConversationFactSubject(f.Subject), subject, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(f.Unit, unit, StringComparison.OrdinalIgnoreCase)
                        && IsConversationFactObjectApplicable(f, objects, false)
                        && (objects.Count == 0 || !string.IsNullOrWhiteSpace(f.ObjectId))).ToList();
                if (facts.Count == 0 || facts.Any(f => f.IsConflicted || !f.NumericValue.HasValue)) return null;
                var values = facts.Select(f => f.NumericValue.Value).Distinct().ToList();
                return values.Count == 1 ? (decimal?)values[0] : null;
            };
            var a = read(left);
            var b = read(right);
            if (!a.HasValue || !b.HasValue) return null;
            switch (match.Groups["op"].Value)
            {
                case ">=": return a.Value >= b.Value;
                case "<=": return a.Value <= b.Value;
                case ">": return a.Value > b.Value;
                case "<": return a.Value < b.Value;
                case "!=": return a.Value != b.Value;
                default: return a.Value == b.Value;
            }
        }

        // of:<complete object identity>:<numeric condition>. Explicitly
        // selected objects can participate in one expression without pooling
        // their values. The query must identify the exact object and product.
        private static bool? EvaluateObjectNumericCondition(KnowledgeV2Query query, string atom)
        {
            if (query == null || query.ProductEvidenceConflict || query.ObjectEvidenceConflict) return null;
            var match = Regex.Match(atom ?? "", @"^of:(?<owner>[^:]{1,100}):(?<fact>.+)$",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            var refs = match.Groups["owner"].Value.Split('+')
                .Select(x => x.Trim().Replace('=', ':').ToLowerInvariant()).ToList();
            if (refs.Count == 0 || refs.Count > 5 || HasMultipleObjectValuesPerKind(refs)
                || refs.Any(x => !Regex.IsMatch(x, @"^(?:对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务):[^:+\s=]{1,48}$")))
                return null;
            var requested = new HashSet<string>(query.ObjectReferences ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (!refs.All(requested.Contains)) return null;
            var products = NormalizeProductIds((query.Entities ?? new List<string>()).Where(IsProductEntity));
            if (products.Count > 1) return null;
            var product = products.FirstOrDefault() ?? "";
            var inner = match.Groups["fact"].Value.Trim();
            // Property/state selectors use the same exact identity as numeric
            // selectors. Do not let generic text or another object prove them.
            var property = Regex.Match(inner, @"^prop:(?<key>[\p{L}]{1,24})(?<op>==|!=)(?<value>[\p{L}\p{N}_-]{1,40})$", RegexOptions.IgnoreCase);
            var state = Regex.Match(inner, @"^state:(?<subject>[\p{L}\p{N}_]{1,40}):(?<predicate>[a-z]{1,24}):(?<value>yes|no)$", RegexOptions.IgnoreCase);
            if (property.Success || state.Success)
            {
                var exactSubject = property.Success ? "属性:" + property.Groups["key"].Value.ToLowerInvariant()
                    : NormalizeConversationFactSubject(state.Groups["subject"].Value);
                var predicate = property.Success ? "property" : state.Groups["predicate"].Value.ToLowerInvariant();
                if (predicate == "relation" || (!property.Success && predicate == "property")) return null;
                var owned = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>()).Where(f =>
                    f != null && !string.IsNullOrWhiteSpace(f.ObjectId)
                    && string.Equals(f.ProductId ?? "", product, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(NormalizeConversationFactSubject(f.Subject), exactSubject, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.Predicate, predicate, StringComparison.OrdinalIgnoreCase)
                    && new HashSet<string>(string.IsNullOrWhiteSpace(f.CompositeObjectScope)
                        ? new[] { f.ObjectId } : f.CompositeObjectScope.Split('\u001f'),
                        StringComparer.OrdinalIgnoreCase).SetEquals(refs)).ToList();
                if (owned.Count == 0 || owned.Any(f => f.IsConflicted || !f.Value.HasValue
                    || f.NumericValue.HasValue || string.IsNullOrWhiteSpace(f.Evidence))) return null;
                if (property.Success)
                {
                    if (owned.Any(f => f.Value != true || string.IsNullOrWhiteSpace(f.TextValue))) return null;
                    var observed = owned.Select(f => f.TextValue).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (observed.Count != 1) return null;
                    var same = string.Equals(observed[0], property.Groups["value"].Value, StringComparison.OrdinalIgnoreCase);
                    return property.Groups["op"].Value == "==" ? same : !same;
                }
                var polarities = owned.Select(f => f.Value.Value).Distinct().ToList();
                if (polarities.Count != 1) return null;
                return polarities[0] == string.Equals(state.Groups["value"].Value, "yes", StringComparison.OrdinalIgnoreCase);
            }
            var condition = NumericCondition.Match(inner);
            if (!condition.Success) return null;
            var subject = NormalizeConversationFactSubject(condition.Groups["label"].Value);
            var unit = condition.Groups["unit"].Value;
            decimal target;
            if (!decimal.TryParse(condition.Groups["value"].Value, NumberStyles.Number,
                CultureInfo.InvariantCulture, out target)) return null;
            var facts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>()).Where(f =>
                f != null && !string.IsNullOrWhiteSpace(f.ObjectId)
                && string.Equals(f.ProductId ?? "", product, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeConversationFactSubject(f.Subject), subject, StringComparison.OrdinalIgnoreCase)
                && new HashSet<string>(string.IsNullOrWhiteSpace(f.CompositeObjectScope)
                    ? new[] { f.ObjectId } : f.CompositeObjectScope.Split('\u001f'),
                    StringComparer.OrdinalIgnoreCase).SetEquals(refs)).ToList();
            if (facts.Count == 0 || facts.Any(f => f.IsConflicted || !f.NumericValue.HasValue
                || !string.Equals(f.Unit ?? "", unit, StringComparison.OrdinalIgnoreCase))) return null;
            var values = facts.Select(f => f.NumericValue.Value).Distinct().ToList();
            if (values.Count != 1) return null;
            var actual = values[0];
            switch (condition.Groups["op"].Value)
            {
                case ">=": case "≥": case "不少于": case "不低于": case "至少": return actual >= target;
                case "<=": case "≤": case "不超过": case "至多": case "最多": return actual <= target;
                case ">": case "大于": return actual > target;
                case "<": case "小于": return actual < target;
                case "!=": return actual != target;
                default: return actual == target;
            }
        }

        // ocmp:<model=value[+attribute=value]>:<subject>:<unit>:<op>:<other object>.
        // Optional single product scope comes from the current query. Distinct
        // products or incomplete composite identity cannot be guessed.
        private static bool? EvaluateObjectComparison(KnowledgeV2Query query, string atom)
        {
            var match = Regex.Match(atom ?? "", @"^ocmp:(?<left>[^:]{1,100}):(?<subject>[\p{L}\p{N}_]{1,40}):(?<unit>[\p{L}%]{1,12}):(?<op>>=|<=|==|!=|>|<):(?<right>[^:]{1,100})$",
                RegexOptions.IgnoreCase);
            if (!match.Success || query == null || query.ProductEvidenceConflict || query.ObjectEvidenceConflict)
                return null;
            Func<string, List<string>> parse = text =>
            {
                var refs = text.Split('+').Select(x => x.Trim().Replace('=', ':').ToLowerInvariant()).ToList();
                return refs.Count == 0 || refs.Count > 10 || HasMultipleObjectValuesPerKind(refs)
                    || refs.Any(x => !Regex.IsMatch(x, @"^(?:对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务):[^:+\s=]{1,48}$"))
                    ? null : refs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            };
            var left = parse(match.Groups["left"].Value);
            var right = parse(match.Groups["right"].Value);
            if (left == null || right == null || new HashSet<string>(left, StringComparer.OrdinalIgnoreCase).SetEquals(right)
                || !new HashSet<string>(left.Select(x => x.Split(':')[0]), StringComparer.OrdinalIgnoreCase)
                    .SetEquals(right.Select(x => x.Split(':')[0]))) return null;
            var requested = new HashSet<string>(query.ObjectReferences ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (!left.Concat(right).All(requested.Contains)) return null;
            var products = (query.Entities ?? new List<string>()).Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (products.Count > 1) return null;
            var product = products.FirstOrDefault() ?? "";
            var subject = NormalizeConversationFactSubject(match.Groups["subject"].Value);
            var unit = match.Groups["unit"].Value;
            Func<List<string>, decimal?> read = refs =>
            {
                var facts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>()).Where(f =>
                    f != null && !string.IsNullOrWhiteSpace(f.ObjectId)
                    && string.Equals(f.ProductId ?? "", product, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(NormalizeConversationFactSubject(f.Subject), subject, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.Unit, unit, StringComparison.OrdinalIgnoreCase)
                    && new HashSet<string>(string.IsNullOrWhiteSpace(f.CompositeObjectScope)
                        ? new[] { f.ObjectId } : f.CompositeObjectScope.Split('\u001f'),
                        StringComparer.OrdinalIgnoreCase).SetEquals(refs)).ToList();
                if (facts.Count == 0 || facts.Any(f => f.IsConflicted || !f.NumericValue.HasValue)) return null;
                var values = facts.Select(f => f.NumericValue.Value).Distinct().ToList();
                return values.Count == 1 ? (decimal?)values[0] : null;
            };
            var a = read(left);
            var b = read(right);
            if (!a.HasValue || !b.HasValue) return null;
            switch (match.Groups["op"].Value)
            {
                case ">=": return a.Value >= b.Value;
                case "<=": return a.Value <= b.Value;
                case ">": return a.Value > b.Value;
                case "<": return a.Value < b.Value;
                case "!=": return a.Value != b.Value;
                default: return a.Value == b.Value;
            }
        }

        // Explicit property equality/inequality and directed dependency checks
        // are evaluated only from typed, current, same-object observations.
        // Missing evidence is unknown; no reverse or transitive edge inference.
        // Reachability is a separate relation from direct dependency. A path
        // is true only with individually observed positive edges; absence of
        // a path is unknown, not proof of independence.
        private static bool? EvaluateExplicitDependencyPath(KnowledgeV2Query query, string atom)
        {
            return TraceExplicitDependencyPath(query, atom) == null ? (bool?)null : true;
        }

        // Produce the proof from the very same evaluator used by applicability.
        // Never re-infer a path from the model's explanation or from unrelated
        // context after the condition has been evaluated.
        internal static KnowledgeV2DependencyProof TraceExplicitDependencyPath(KnowledgeV2Query query, string atom)
        {
            if (query == null || query.ProductEvidenceConflict || query.ObjectEvidenceConflict) return null;
            var match = Regex.Match(atom ?? "", @"^opath:(?<from>[^:]{1,100}):(?<to>[^:]{1,100})$",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            var requested = new HashSet<string>(query.ObjectReferences ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            Func<string, string> canonical = text =>
            {
                var refs = text.Split('+').Select(x => x.Trim().Replace('=', ':').ToLowerInvariant()).ToList();
                if (refs.Count == 0 || refs.Count > 5 || HasMultipleObjectValuesPerKind(refs)
                    || refs.Any(x => !requested.Contains(x))) return null;
                return CanonicalRelationObject(refs);
            };
            var start = canonical(match.Groups["from"].Value);
            var end = canonical(match.Groups["to"].Value);
            if (start == null || end == null || start == end) return null;
            var products = (query.Entities ?? new List<string>()).Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (products.Count > 1) return null;
            var product = products.FirstOrDefault() ?? "";
            const string prefix = "关系:依赖:";
            var edges = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>())
                .Where(f => f != null && f.Predicate == "relation"
                    && (f.Subject ?? "").StartsWith(prefix, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(f.ObjectId)
                    && string.Equals(f.ProductId ?? "", product, StringComparison.OrdinalIgnoreCase))
                .Select(f => new {
                    From = canonical(CanonicalRelationObject(string.IsNullOrWhiteSpace(f.CompositeObjectScope)
                        ? new[] { f.ObjectId } : f.CompositeObjectScope.Split('\u001f'))),
                    To = canonical(f.Subject.Substring(prefix.Length)), Fact = f
                }).Where(x => x.From != null && x.To != null).GroupBy(x => Tuple.Create(x.From, x.To)).ToList();
            if (edges.Count > 32) return null;
            // An explicit negative/contradictory endpoint assertion cannot
            // be superseded by a guessed indirect dependency.
            if (edges.Any(g => g.Key.Item1 == start && g.Key.Item2 == end
                && g.Any(x => x.Fact.IsConflicted || x.Fact.Value != true))) return null;
            var adjacency = edges.Where(g => g.All(x => !x.Fact.IsConflicted && x.Fact.Value == true
                    && !string.IsNullOrWhiteSpace(x.Fact.Evidence)))
                .Select(g =>
                {
                    var witness = g.Select(x => x.Fact).OrderByDescending(x => x.ObservedAt)
                        .ThenBy(x => x.Evidence, StringComparer.Ordinal).First();
                    return new KnowledgeV2DependencyProofStep
                    {
                        From = g.Key.Item1, To = g.Key.Item2, ProductId = product,
                        Evidence = witness.Evidence, ObservedAt = witness.ObservedAt
                    };
                }).GroupBy(x => x.From).ToDictionary(g => g.Key,
                    g => g.OrderBy(x => x.To, StringComparer.Ordinal).ToList());
            var queue = new Queue<Tuple<string, int>>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { start };
            var predecessor = new Dictionary<string, KnowledgeV2DependencyProofStep>(StringComparer.Ordinal);
            queue.Enqueue(Tuple.Create(start, 0));
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                if (node.Item2 >= 6) continue;
                List<KnowledgeV2DependencyProofStep> next;
                if (!adjacency.TryGetValue(node.Item1, out next)) continue;
                foreach (var edge in next)
                {
                    if (!visited.Add(edge.To)) continue;
                    predecessor[edge.To] = edge;
                    if (edge.To == end)
                    {
                        var path = new List<KnowledgeV2DependencyProofStep>();
                        var cursor = end;
                        while (cursor != start)
                        {
                            var step = predecessor[cursor];
                            path.Add(step);
                            cursor = step.From;
                        }
                        path.Reverse();
                        return new KnowledgeV2DependencyProof { Condition = atom, Steps = path };
                    }
                    queue.Enqueue(Tuple.Create(edge.To, node.Item2 + 1));
                }
            }
            return null;
        }

        internal static List<KnowledgeV2DependencyProof> GetApplicableDependencyProofs(
            KnowledgeV2Record record, KnowledgeV2Query query)
        {
            var result = new List<KnowledgeV2DependencyProof>();
            string reason;
            if (record == null || query == null || !IsApplicable(record, query, out reason)) return result;
            // Collect positive path witnesses only. An OR branch may be a
            // witness without being a necessary condition; never label it so.
            var terms = NormalizeScopeTerms(record.RequiredContext)
                .Concat(NormalizeScopeTerms(record.Conditions));
            var atoms = terms.SelectMany(term => Regex.Split(
                    term.StartsWith("expr:", StringComparison.OrdinalIgnoreCase) ? term.Substring(5) : term,
                    @"(&&|\|\||!(?!=)|\(|\))"))
                .Select(x => x.Trim()).Where(x => x.StartsWith("opath:", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(6);
            foreach (var atom in atoms)
            {
                var proof = TraceExplicitDependencyPath(query, atom);
                if (proof != null) result.Add(proof);
            }
            return result;
        }

        private static bool? EvaluateExplicitObjectRelation(KnowledgeV2Query query, string atom)
        {
            if (query == null || query.ProductEvidenceConflict || query.ObjectEvidenceConflict) return null;
            var property = Regex.Match(atom ?? "", @"^oprop:(?<left>[^:]{1,100}):(?<key>[\p{L}]{1,24}):(?<op>==|!=):(?<right>[^:]{1,100})$",
                RegexOptions.IgnoreCase);
            var relation = Regex.Match(atom ?? "", @"^orel:(?<left>[^:]{1,100}):depends:(?<right>[^:]{1,100})$",
                RegexOptions.IgnoreCase);
            if (!property.Success && !relation.Success) return null;
            var m = property.Success ? property : relation;
            Func<string, List<string>> parse = text =>
            {
                var refs = text.Split('+').Select(x => x.Trim().Replace('=', ':').ToLowerInvariant()).ToList();
                return refs.Count == 0 || refs.Count > 5 || HasMultipleObjectValuesPerKind(refs)
                    || refs.Any(x => !Regex.IsMatch(x, @"^(?:对象|规格|型号|颜色|尺寸|版本|款式|配置|套餐|批次|部件|项目|服务):[^:+\s=]{1,48}$"))
                    ? null : refs;
            };
            var left = parse(m.Groups["left"].Value);
            var right = parse(m.Groups["right"].Value);
            if (left == null || right == null || new HashSet<string>(left, StringComparer.OrdinalIgnoreCase).SetEquals(right)) return null;
            var requested = new HashSet<string>(query.ObjectReferences ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (!left.Concat(right).All(requested.Contains)) return null;
            var products = (query.Entities ?? new List<string>()).Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (products.Count > 1) return null;
            var product = products.FirstOrDefault() ?? "";
            Func<List<string>, string, string, List<KnowledgeV2ConversationFact>> read = (refs, subject, predicate) =>
                (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>()).Where(f =>
                    f != null && !string.IsNullOrWhiteSpace(f.ObjectId)
                    && string.Equals(f.ProductId ?? "", product, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.Subject, subject, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.Predicate, predicate, StringComparison.OrdinalIgnoreCase)
                    && new HashSet<string>(string.IsNullOrWhiteSpace(f.CompositeObjectScope)
                        ? new[] { f.ObjectId } : f.CompositeObjectScope.Split('\u001f'),
                        StringComparer.OrdinalIgnoreCase).SetEquals(refs)).ToList();
            if (relation.Success)
            {
                var facts = read(left, "关系:依赖:" + CanonicalRelationObject(right), "relation");
                if (facts.Count == 0 || facts.Any(f => f.IsConflicted || !f.Value.HasValue)) return null;
                var values = facts.Select(f => f.Value.Value).Distinct().ToList();
                return values.Count == 1 ? (bool?)values[0] : null;
            }
            var key = "属性:" + m.Groups["key"].Value.ToLowerInvariant();
            Func<List<string>, string> readProperty = refs =>
            {
                var facts = read(refs, key, "property");
                if (facts.Count == 0 || facts.Any(f => f.IsConflicted || f.Value != true
                    || string.IsNullOrWhiteSpace(f.TextValue))) return null;
                var values = facts.Select(f => f.TextValue).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return values.Count == 1 ? values[0] : null;
            };
            var a = readProperty(left);
            var b = readProperty(right);
            if (a == null || b == null) return null;
            var same = string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            return m.Groups["op"].Value == "==" ? same : !same;
        }

        private static bool TryEvaluateNumericFactCondition(
            KnowledgeV2Query query, string atom, string requiredProductId, out bool? result)
        {
            result = null;
            var condition = NumericCondition.Match(atom ?? string.Empty);
            if (!condition.Success) return false;

            decimal target;
            if (!decimal.TryParse(condition.Groups["value"].Value, NumberStyles.Number,
                CultureInfo.InvariantCulture, out target)) return true;

            var label = NormalizeConversationFactSubject(condition.Groups["label"].Value);
            var unit = condition.Groups["unit"].Value;
            var requestedProducts = (query.Entities ?? new List<string>())
                .Where(IsProductEntity)
                .Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var subjectFacts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>())
                .Where(fact => fact != null
                    && string.Equals(NormalizeConversationFactSubject(fact.Subject), label,
                        StringComparison.OrdinalIgnoreCase)
                    && (fact.NumericValue.HasValue || fact.IsConflicted
                        || string.Equals(fact.Unit ?? string.Empty, unit, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var requestedObjects = query.ObjectReferences ?? new List<string>();
            var scopeSensitiveNumeric = IsProductScopedConversationFact(label, "amount")
                || IsObjectScopedConversationFact(label, "amount")
                || subjectFacts.Any(f => !string.IsNullOrWhiteSpace(f.ObjectId)
                    || !string.IsNullOrWhiteSpace(f.CompositeObjectScope));
            // A scalar condition has no object selector. Explicit comparisons use
            // ocmp/cmp instead; one model's value cannot authorize a joint query.
            if (scopeSensitiveNumeric
                && (query.ObjectEvidenceConflict || HasMultipleObjectValuesPerKind(requestedObjects)
                    || (string.IsNullOrWhiteSpace(requiredProductId)
                        && (query.ProductEvidenceConflict || requestedProducts.Count > 1))))
                return true;
            var matchingFacts = subjectFacts.Where(fact =>
                IsConversationFactObjectApplicable(fact, requestedObjects, query.ObjectEvidenceConflict)
                && (string.IsNullOrWhiteSpace(requiredProductId)
                    ? (string.IsNullOrWhiteSpace(fact.ProductId)
                        ? (!IsProductScopedConversationFact(fact.Subject, fact.Predicate)
                            || (requestedProducts.Count == 0 && !query.ProductEvidenceConflict))
                        : (!query.ProductEvidenceConflict && requestedProducts.Count == 1
                            && string.Equals(fact.ProductId, requestedProducts[0], StringComparison.OrdinalIgnoreCase)))
                    : (string.IsNullOrWhiteSpace(fact.ProductId)
                        ? !IsProductScopedConversationFact(fact.Subject, fact.Predicate)
                        : string.Equals(fact.ProductId, requiredProductId, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            // If a fact for this numeric subject exists but belongs to another
            // product (or the query's product scope is ambiguous), do not fall
            // back to pooled text evidence and accidentally satisfy this scope.
            if (matchingFacts.Count == 0)
                return subjectFacts.Count > 0
                    || (scopeSensitiveNumeric && requestedProducts.Count > 1);
            if (matchingFacts.Any(x => x.IsConflicted || !x.NumericValue.HasValue
                || !string.Equals(x.Unit ?? string.Empty, unit, StringComparison.OrdinalIgnoreCase)))
                return true;

            var observed = matchingFacts.Select(x => x.NumericValue.Value).Distinct().ToList();
            if (observed.Count != 1) return true;

            var actual = observed[0];
            switch (condition.Groups["op"].Value)
            {
                case ">=": case "≥": case "不少于": case "不低于": case "至少": result = actual >= target; break;
                case "<=": case "≤": case "不超过": case "至多": case "最多": result = actual <= target; break;
                case ">": case "大于": result = actual > target; break;
                case "<": case "小于": result = actual < target; break;
                case "!=": result = actual != target; break;
                default: result = actual == target; break;
            }
            return true;
        }

        // Record-local synonyms are explicit configuration, not inferred from
        // arbitrary similar text. An alias never grants another shop authority.
        // syn:canonical/alias1/alias2 and on:productId:atom can be composed
        // inside expr: rules; conflicting alias evidence remains unknown.
        private static bool? EvaluateConditionAtom(string text, string atom)
        {
            atom = (atom ?? string.Empty).Trim();
            if (atom.Length == 0 || atom.Length > 256) return null;
            var scoped = Regex.Match(atom, @"^on:(?<id>\d{8,20}):(?<fact>.+)$", RegexOptions.IgnoreCase);
            if (scoped.Success)
            {
                var product = scoped.Groups["id"].Value;
                var inner = scoped.Groups["fact"].Value.Trim();
                if (inner.StartsWith("on:", StringComparison.OrdinalIgnoreCase)
                    || inner.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)) return null;
                // A fact about A cannot satisfy a requirement for B. Only
                // clauses explicitly identifying exactly one product qualify.
                var owned = CurrentConditionClauses(text).Where(clause =>
                {
                    var ids = ExtractProductIds(clause);
                    return (ids.Count == 1 && ids[0] == product)
                        || (ids.Contains(product, StringComparer.OrdinalIgnoreCase)
                            && HasCollectiveConversationFactScope(clause));
                });
                var scopedText = string.Join("；", owned);
                if (scopedText.Length == 0) return null;
                text = scopedText;
                atom = inner;
            }
            if (atom.StartsWith("syn:", StringComparison.OrdinalIgnoreCase))
            {
                var variants = atom.Substring(4).Split('/').Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (variants.Count < 2 || variants.Count > 8
                    || variants.Any(x => x.Length == 0 || x.Length > 40 || x.Contains(":")
                        || Regex.IsMatch(x, @"[!()&|<>=，。；;！？?]"))) return null;
                var values = new HashSet<bool>();
                foreach (var variant in variants)
                {
                    bool contradictory;
                    var value = ReadConditionEvidence(text, variant, out contradictory);
                    if (contradictory) return null;
                    if (value.HasValue) values.Add(value.Value);
                }
                return values.Count == 1 ? (bool?)values.Single() : null;
            }
            bool? comparison;
            if (TryEvaluateNumericCondition(text, atom, out comparison)) return comparison;
            var negativeAtom = Regex.Match(atom, @"^(?:没有|不具备|不满足|未拥有)(?<term>.+)$");
            if (negativeAtom.Success)
            {
                var evidence = ExplicitConditionEvidence(text, negativeAtom.Groups["term"].Value);
                return evidence.HasValue ? (bool?)!evidence.Value : null;
            }
            // A causal or conditional conclusion is not itself a proven
            // premise. Require separately configured antecedents.
            if (Regex.IsMatch(atom, @"如果|假如|只要|只有|才会|才可以|就能|就会|所以|因此|导致|意味着|则"))
                return null;
            return ExplicitConditionEvidence(text, atom);
        }

        // Only current, declarative text is evidence. An ambiguous assertion,
        // reported speech, a question or a hypothetical does not establish a fact.
        private static readonly Regex UncertainCondition = new Regex(
            @"如果|假如|假设|假定|万一|是否|能否|有没有|不确定|不知道|想确认|听说|据说|别人说|朋友说|可能|也许|好像|计划|打算|准备|希望|想要|曾经|以前|之前|过去|原来|当时|或者|或许|二选一|[？?]$|吗[！!]?$|么[！!]?$|呢[！!]?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static IEnumerable<string> CurrentConditionClauses(string text)
        {
            // Quotes and examples are not assertions of the buyer's own current
            // state. Keep comma/decimal punctuation intact inside numeric values.
            var source = Regex.Replace(text ?? string.Empty, @"[“「『《""][^”」』》""]*[”」』》""]", " ");
            foreach (Match sentence in Regex.Matches(source, @"[^。；;！？!?\r\n]+[！？!?]?"))
            {
                // A hypothetical antecedent also governs the following comma
                // clause: "如果买了，会员已开通" is not a current state.
                if (Regex.IsMatch(sentence.Value, @"如果|假如|假设|假定|万一|假使|倘若|假若|只要|只有.{1,80}才|一旦|假如说")) continue;
                // A conclusion or reported premise cannot become a new observed
                // fact merely because a comma separates it from the causal cue.
                if (Regex.IsMatch(sentence.Value, @"因为|由于|所以|因此|因而|故而|从而|进而|以致|导致|造成|使得|源于|归因于|引起|促成|缘于|因[^。；;！？!?]{1,60}而|原因(?:在于|是)|由此可见|这说明|意味着|证明|推断|据说|听说|朋友说|别人说")) continue;
                foreach (Match part in Regex.Matches(sentence.Value, @"(?:\d[,.]\d|[^，,！？!?])+[！？!?]?"))
                {
                    var clause = Regex.Replace(part.Value, @"\s+", string.Empty);
                    if (clause.Length > 0 && !UncertainCondition.IsMatch(clause)
                        && !Regex.IsMatch(clause, @"(?:所以|因此|由此|可见|说明|意味着|推测|应该是|推断|导致)"))
                        yield return clause;
                }
            }
        }

        internal static string BuildCurrentConditionEvidence(string message)
        {
            // Only declarative clauses survive; questions, hypotheticals, reported
            // speech and uncertain statements are never condition evidence.
            return string.Join("；", CurrentConditionClauses(message));
        }

        internal static bool IsProductScopedConversationFact(string subject, string predicate)
        {
            var normalized = Compact(NormalizeConversationFactSubject(subject));
            return predicate == "property" || predicate == "relation" || Regex.IsMatch(normalized,
                @"会员|账号|账户|订单|商品|产品|套餐|权益|资格|设备|型号|版本|系统|订阅|充值|服务|数量|件数|次数|金额|价格|库存|有效期");
        }

        private static string BuildCompositeObjectScope(IList<string> objects)
        {
            if (objects == null || objects.Count < 2 || HasMultipleObjectValuesPerKind(objects))
                return string.Empty;
            return string.Join("\u001f", objects.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }

        internal static bool IsConversationFactObjectApplicable(
            KnowledgeV2ConversationFact fact, IList<string> requestedObjects, bool objectConflict)
        {
            if (fact == null) return false;
            if (string.IsNullOrWhiteSpace(fact.ObjectId) && string.IsNullOrWhiteSpace(fact.CompositeObjectScope))
                return true;
            if (objectConflict || requestedObjects == null || requestedObjects.Count == 0)
                return false;
            if (!string.IsNullOrWhiteSpace(fact.ObjectId)
                && !requestedObjects.Contains(fact.ObjectId, StringComparer.OrdinalIgnoreCase)) return false;
            return string.IsNullOrWhiteSpace(fact.CompositeObjectScope)
                || fact.CompositeObjectScope.Split('\u001f')
                    .All(x => requestedObjects.Contains(x, StringComparer.OrdinalIgnoreCase));
        }

        internal static bool IsObjectScopedConversationFact(string subject, string predicate)
        {
            var normalized = Compact(NormalizeConversationFactSubject(subject));
            return predicate == "property" || predicate == "relation" || Regex.IsMatch(normalized,
                @"设备|型号|版本|系统|平台|颜色|尺寸|规格|配置|部件|功能|对象|接口|端口|屏幕");
        }

        private static KnowledgeV2ConversationFact CopyConversationFactWithProductScope(
            KnowledgeV2ConversationFact fact, string productId)
        {
            return new KnowledgeV2ConversationFact
            {
                ProductId = productId,
                ObjectId = fact.ObjectId,
                CompositeObjectScope = fact.CompositeObjectScope,
                Subject = fact.Subject,
                Predicate = fact.Predicate,
                Value = fact.Value,
                NumericValue = fact.NumericValue,
                Unit = fact.Unit,
                TextValue = fact.TextValue,
                Evidence = fact.Evidence,
                ObservedAt = fact.ObservedAt,
                IsConflicted = fact.IsConflicted
            };
        }

        internal static List<KnowledgeV2ConversationFact> ScopeConversationFactsToQueryContext(
            IEnumerable<KnowledgeV2ConversationFact> facts,
            KnowledgeV2Query query,
            IList<string> requestedProductIds,
            IList<string> memoryProductIds)
        {
            var productIds = (requestedProductIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var priorProducts = (memoryProductIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var canInheritSingleProduct = query != null && query.ContextDependent
                && !query.ProductEvidenceConflict && productIds.Count == 1
                && priorProducts.Count == 1
                && string.Equals(productIds[0], priorProducts[0], StringComparison.OrdinalIgnoreCase);
            var result = new List<KnowledgeV2ConversationFact>();
            foreach (var fact in facts ?? Enumerable.Empty<KnowledgeV2ConversationFact>())
            {
                if (fact == null) continue;
                if (canInheritSingleProduct && !fact.IsConflicted
                    && string.IsNullOrWhiteSpace(fact.ProductId)
                    && IsProductScopedConversationFact(fact.Subject, fact.Predicate))
                    result.Add(CopyConversationFactWithProductScope(fact, productIds[0]));
                else
                    result.Add(fact);
            }
            return result;
        }

        internal static List<KnowledgeV2ConversationFact> ExtractConversationFacts(
            string text, KnowledgeV2Query query, KnowledgeV2WorkingMemory memory, DateTime observedAt)
        {
            var extracted = new List<KnowledgeV2ConversationFact>();
            if (string.IsNullOrWhiteSpace(text) || query == null || query.ProductEvidenceConflict
                || query.ObjectEvidenceConflict || HighRisk.IsMatch(text) || SensitiveConversationFact.IsMatch(
                    Regex.Replace(text, @"(?i)(?:(?:商品|产品)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}", string.Empty)))
                return extracted;

            var queryProductIds = (query.Entities ?? new List<string>())
                .Where(IsProductEntity).Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var raw in CurrentConditionClauses(text).Take(20))
            {
                var clause = (raw ?? string.Empty).Trim();
                if (clause.Length < 2 || clause.Length > 300 || HighRisk.IsMatch(clause)) continue;
                var productIds = ExtractProductIds(clause);
                if (productIds.Count > 1 && !HasCollectiveConversationFactScope(clause)) continue;
                var objectIds = ExtractNamedObjectReferences(clause);
                // Exact edge and categorical property observations are
                // extracted before numeric/general fact parsing.
                List<string> from, to;
                bool depends;
                var explicitDependency = TryParseExplicitDependency(clause, out from, out to, out depends);
                var property = Regex.Match(clause, @"属性[:：](?<key>[\p{L}]{1,24})[=＝](?<value>[\p{L}\p{N}_-]{1,40})$",
                    RegexOptions.IgnoreCase);
                if (explicitDependency || property.Success)
                {
                    if (queryProductIds.Count > 1 || productIds.Count > 1) continue;
                    var productId = productIds.FirstOrDefault() ?? queryProductIds.FirstOrDefault() ?? "";
                    var owners = explicitDependency ? from : objectIds;
                    if (owners.Count == 0 || HasMultipleObjectValuesPerKind(owners)) continue;
                    if (!explicitDependency && Regex.IsMatch(property.Groups["key"].Value,
                        @"账号|账户|密码|手机号|身份证|姓名|地址|订单|电话|邮箱|支付|银行卡")) continue;
                    var scope = BuildCompositeObjectScope(owners);
                    var relationSubject = explicitDependency ? "关系:依赖:" + CanonicalRelationObject(to)
                        : "属性:" + property.Groups["key"].Value.ToLowerInvariant();
                    foreach (var owner in owners)
                        extracted.Add(new KnowledgeV2ConversationFact
                        {
                            ProductId = productId, ObjectId = owner, CompositeObjectScope = scope,
                            Subject = relationSubject, Predicate = explicitDependency ? "relation" : "property",
                            Value = explicitDependency ? depends : true,
                            TextValue = explicitDependency ? CanonicalRelationObject(to) : property.Groups["value"].Value.ToLowerInvariant(),
                            Evidence = clause, ObservedAt = observedAt
                        });
                    continue;
                }
                if (objectIds.Count == 0 && query.IsOrdinalObjectReference
                    && !query.ObjectEvidenceConflict && !string.IsNullOrWhiteSpace(query.ResolvedObjectReference))
                    objectIds.Add(query.ResolvedObjectReference);
                if (objectIds.Count == 0 && query.ContextDependent
                    && !query.ObjectEvidenceConflict && query.ObjectReferences != null
                    && query.ObjectReferences.Count > 0)
                    objectIds.AddRange(query.ObjectReferences);
                var repeatedObjectKind = objectIds.Select(x => x.Split(':')[0])
                    .GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);
                if (repeatedObjectKind && (!HasCollectiveConversationFactScope(clause)
                    || objectIds.Select(x => x.Split(':')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1))
                    continue;
                var compositeObjectScope = BuildCompositeObjectScope(objectIds);
                var objectScopes = objectIds.Count == 0
                    ? new List<string> { string.Empty }
                    : objectIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                var age = Regex.Matches(clause, @"(?:我|本人|用户)?(?:今年|现在|目前)?"
                    + ExactObservedNumber + @"\s*岁");
                var quantity = Regex.Matches(clause, @"(?:我|本人|用户)?(?:买了|购买了|下单了|有|持有|一共|共)?\s*"
                    + ExactObservedNumber + @"\s*(?<unit>件|个|台|张|份|套)");
                var registrationDuration = Regex.Matches(clause,
                    @"(?:我|本人|用户)?(?:已经|已)?(?:账号注册|注册)(?:时间|时长)?(?:了|至今|已经|已)?"
                    + ExactObservedNumber + @"(?<unit>工作日|天|日|个月|月|年)");
                var membershipDuration = Regex.Matches(clause,
                    @"(?:我|本人|用户)?(?:已经|已)?(?:成为会员|开通会员|入会|会员)(?:时间|时长)?(?:了|至今|已经|已满|满|已)?"
                    + ExactObservedNumber + @"(?<unit>工作日|天|日|个月|月|年)");
                var labeledNumeric = Regex.Matches(clause,
                    @"(?<label>累计购买金额|订单金额|购买数量|购买次数|会员等级|年龄|数量|件数|等级|余额|价格|售价|金额|积分|版本|人数|次数|注册时长|注册天数|会员时长|会员天数|账号时长|账号天数|累计消费|累计充值|有效期|库存)\s*(?:为|是|有|达到|剩余|还有|目前|现在|[:：=])?\s*"
                    + ExactObservedNumber + @"\s*(?<unit>工作日|个月|分钟|小时|天|日|月|年|岁|件|个|台|张|份|套|元|美元|积分|级|次|人|GB|TB|%)?",
                    RegexOptions.IgnoreCase);
                var unitNumeric = Regex.Matches(clause,
                    @"(?:(?:我|本人|用户)?(?:有|还有|剩余|目前|现在)?)"
                    + ExactObservedNumber + @"(?<unit>积分|元|级|次|人|GB|TB)",
                    RegexOptions.IgnoreCase);
                // Pick one interpretation per exact number span. Explicit labels
                // win over generic unit inference, but independent spans survive.
                var observations = new List<Tuple<Match, string, string>>();
                Action<MatchCollection, Func<Match, string>, Func<Match, string>> addNumeric =
                    (matches, getSubject, getUnit) =>
                    {
                        foreach (Match hit in matches)
                        {
                            var numberSpan = hit.Groups["value"];
                            if (!numberSpan.Success || observations.Any(x =>
                            {
                                var other = x.Item1.Groups["value"];
                                return other.Index < numberSpan.Index + numberSpan.Length
                                    && numberSpan.Index < other.Index + other.Length;
                            })) continue;
                            observations.Add(Tuple.Create(hit, getSubject(hit), getUnit(hit)));
                        }
                    };
                addNumeric(labeledNumeric, x => NormalizeConversationFactSubject(x.Groups["label"].Value),
                    x => x.Groups["unit"].Value);
                addNumeric(registrationDuration, x => "注册时长", x => x.Groups["unit"].Value);
                addNumeric(membershipDuration, x => "会员时长", x => x.Groups["unit"].Value);
                addNumeric(age, x => "年龄", x => "岁");
                addNumeric(quantity, x => "数量", x => x.Groups["unit"].Value);
                addNumeric(unitNumeric, x => x.Groups["unit"].Value == "积分" ? "积分"
                    : x.Groups["unit"].Value == "级" ? "等级"
                    : x.Groups["unit"].Value == "次" ? "次数"
                    : x.Groups["unit"].Value == "人" ? "人数" : "金额", x => x.Groups["unit"].Value);
                if (observations.Count > 0)
                {
                    // No positional guessing across products/models. A single
                    // explicit collective value may be shared, distinct values may not.
                    if (IsNonExactNumericObservation(clause)
                        || ((productIds.Count > 1 || repeatedObjectKind)
                            && (observations.Count > 1 || Regex.IsMatch(clause, @"分别")))
                        || observations.Count > 12) continue;
                    foreach (var observation in observations.OrderBy(x => x.Item1.Index))
                    {
                        var numeric = observation.Item1;
                        decimal numericValue;
                        if (!decimal.TryParse(numeric.Groups["value"].Value, NumberStyles.Number,
                            CultureInfo.InvariantCulture, out numericValue)) continue;
                        var numericSubject = observation.Item2;
                        if (numericValue < 0 && (numericSubject == "年龄" || numericSubject == "数量"
                            || numericSubject == "库存")) continue;
                        var numericPredicate = numericSubject == "年龄" ? "age"
                            : numericSubject == "数量" ? "quantity"
                            : numericSubject == "等级" ? "level"
                            : numericSubject == "版本" ? "version"
                            : numericSubject == "注册时长" || numericSubject == "会员时长" || numericSubject == "账号时长"
                                || numericSubject == "有效期" ? "duration"
                            : numericSubject == "次数" || numericSubject == "人数" ? "count" : "amount";
                        var numericUnit = observation.Item3;
                        if (string.IsNullOrWhiteSpace(numericUnit))
                            numericUnit = numericSubject == "积分" ? "积分"
                                : numericSubject == "等级" ? "级" : string.Empty;
                        // Keep evidence local to this number, never copy a different
                        // fact's value into a persisted numeric fact's evidence.
                        var normalizedEvidence = numericSubject + numeric.Groups["value"].Value + numericUnit
                            + "；" + (observations.Count == 1 ? clause : numeric.Value);
                        var numericProductIds = productIds.ToList();
                        if (numericProductIds.Count == 0 && query.IsOrdinalProductReference
                            && !query.ProductEvidenceConflict)
                            numericProductIds.AddRange(queryProductIds.Take(1));
                        if (numericProductIds.Count == 0 && !query.ProductEvidenceConflict
                            && queryProductIds.Count == 1
                            && IsProductScopedConversationFact(numericSubject, numericPredicate))
                            numericProductIds.Add(queryProductIds[0]);
                        var numericScopes = numericProductIds.Count == 0
                            ? new List<string> { string.Empty }
                            : numericProductIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        foreach (var productId in numericScopes)
                        foreach (var objectId in objectScopes)
                            extracted.Add(new KnowledgeV2ConversationFact
                            {
                                ProductId = productId,
                                ObjectId = objectId,
                                CompositeObjectScope = compositeObjectScope,
                                Subject = numericSubject,
                                Predicate = numericPredicate,
                                Value = true,
                                NumericValue = numericValue,
                                Unit = numericUnit,
                                Evidence = normalizedEvidence,
                                ObservedAt = observedAt
                            });
                    }
                    continue;
                }

                var region = Regex.Match(clause, @"(?:我|本人|用户)?(?:目前|现在)?(?:在|来自)(?<value>中国大陆|中国|美国|加拿大|日本|韩国|英国|澳大利亚|新加坡|香港|澳门|台湾)");
                if (region.Success)
                {
                    // Buyer region is global buyer state, never tied to a product or object.
                    var regionEvidence = "地区" + region.Groups["value"].Value + "；" + clause;
                    extracted.Add(new KnowledgeV2ConversationFact
                    {
                        ProductId = string.Empty,
                        ObjectId = string.Empty,
                        Subject = "地区",
                        Predicate = "region",
                        Value = true,
                        TextValue = region.Groups["value"].Value,
                        Evidence = regionEvidence,
                        ObservedAt = observedAt
                    });
                    continue;
                }

                var subjectMatches = ConversationFactSubject.Matches(clause).Cast<Match>()
                    .Where(x => !(string.Equals(x.Value, "商品", StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(clause.Substring(x.Index + x.Length), @"^(?:ID|编号|编码)", RegexOptions.IgnoreCase)))
                    .OrderBy(x => x.Index).ThenByDescending(x => x.Length).ToList();
                if (subjectMatches.Count == 0)
                {
                    var genericFact = GenericSelfFact.Match(clause);
                    if (genericFact.Success)
                    {
                        var genericTerm = Compact(genericFact.Groups["term"].Value);
                        if (genericTerm.Length >= 2)
                        {
                            var genericScopes = productIds.Count == 0
                                ? new List<string> { string.Empty }
                                : productIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            foreach (var productId in genericScopes)
                            foreach (var objectId in objectScopes)
                                extracted.Add(new KnowledgeV2ConversationFact
                                {
                                    ProductId = productId,
                                    ObjectId = objectId,
                                    CompositeObjectScope = compositeObjectScope,
                                    Subject = "自述:" + genericTerm,
                                    Predicate = "identity",
                                    Value = !genericFact.Groups["negative"].Success,
                                    TextValue = genericTerm,
                                    Evidence = clause,
                                    ObservedAt = observedAt
                                });
                        }
                        continue;
                    }
                }
                string subject = subjectMatches.Count > 0
                    ? NormalizeConversationFactSubject(subjectMatches[0].Value)
                    : string.Empty;
                if (subjectMatches.Count > 1
                    && Regex.IsMatch(clause, @"(?:和|与|以及|及|、).{0,12}(?:会员|账号|账户|订单|设备|商品|电视|手机|电脑|套餐|权益|资格)"))
                    continue;
                if (subject.Length == 0 && query.ContextDependent
                    && !string.IsNullOrWhiteSpace(memory == null ? null : memory.Subject)
                    && !(memory.Subject ?? string.Empty).Contains("/"))
                    subject = NormalizeConversationFactSubject(memory.Subject);
                if (subject.Length == 0 || subject.Length > 48) continue;

                var evidenceText = Regex.IsMatch(clause, Regex.Escape(subject), RegexOptions.IgnoreCase)
                    ? clause : subject + clause;
                var predicate = InferConversationFactPredicate(evidenceText, subject);
                // A topic-only follow-up ("年龄条件", "数量要求") contains
                // no numeric observation. Never overwrite a typed numeric fact
                // with a boolean merely because the subject was mentioned.
                if (predicate == "age" || predicate == "quantity" || predicate == "level"
                    || predicate == "count" || predicate == "amount" || predicate == "duration")
                    continue;
                bool contradictory;
                var value = ReadConditionEvidence(evidenceText, subject, out contradictory);
                if (predicate == "cancellation")
                {
                    if (Regex.IsMatch(evidenceText, @"取消|撤销|关闭订单")) value = true;
                }
                else if (predicate == "validity")
                {
                    if (Regex.IsMatch(evidenceText, @"过期|失效|已取消|已到期")) value = false;
                    else if (Regex.IsMatch(evidenceText, @"有效|未过期|正常使用")) value = true;
                }
                else if (predicate == "availability")
                {
                    if (Regex.IsMatch(evidenceText, @"缺货|售罄|无库存")) value = false;
                    else if (Regex.IsMatch(evidenceText, @"有货|现货|库存充足")) value = true;
                }
                else if (predicate == "compatibility")
                {
                    if (Regex.IsMatch(evidenceText, @"不支持|不兼容|不适配|不能用|不可用")) value = false;
                    else if (Regex.IsMatch(evidenceText, @"支持|兼容|适配|可以用|可用")) value = true;
                }
                else if (predicate == "platform")
                {
                    if (Regex.IsMatch(evidenceText, @"不使用|不用|不是|没有|未安装|不支持")) value = false;
                    else if (Regex.IsMatch(evidenceText, @"使用|用的是|系统是|平台是|切换到|改用")) value = true;
                }
                else if (predicate == "activation" && Regex.IsMatch(evidenceText, @"停用|禁用|未激活|未开通"))
                    value = false;
                else if (predicate == "binding" && Regex.IsMatch(evidenceText, @"解绑|已解绑"))
                    value = false;
                else if (predicate == "login" && Regex.IsMatch(evidenceText, @"登出|已登出"))
                    value = false;
                else if (predicate == "installation" && Regex.IsMatch(evidenceText, @"卸载|已卸载"))
                    value = false;
                if (!value.HasValue && !contradictory) continue;

                if (productIds.Count == 0 && query.IsOrdinalProductReference
                    && !query.ProductEvidenceConflict)
                    productIds.AddRange(queryProductIds.Take(1));
                if (productIds.Count == 0 && !query.ProductEvidenceConflict
                    && queryProductIds.Count == 1
                    && IsProductScopedConversationFact(subject, predicate))
                    productIds.Add(queryProductIds[0]);
                var scopes = productIds.Count == 0
                    ? new List<string> { string.Empty }
                    : productIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var productId in scopes)
                foreach (var objectId in objectScopes)
                {
                    extracted.Add(new KnowledgeV2ConversationFact
                    {
                        ProductId = productId,
                        ObjectId = objectId,
                        CompositeObjectScope = compositeObjectScope,
                        Subject = subject,
                        Predicate = predicate,
                        Value = contradictory ? (bool?)null : value,
                        TextValue = ExtractConversationFactTextValue(clause, subject, predicate),
                        Evidence = clause,
                        ObservedAt = observedAt,
                        IsConflicted = contradictory
                    });
                }
            }

            return extracted.GroupBy(FactStateKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var values = group.Where(x => x.Value.HasValue).Select(x => x.Value.Value)
                        .Distinct().ToList();
                    var latest = group.OrderByDescending(x => x.ObservedAt).First();
                    var numericValues = group.Where(x => x.NumericValue.HasValue)
                        .Select(x => x.NumericValue.Value).Distinct().ToList();
                    var textValues = group.Where(x => !string.IsNullOrWhiteSpace(x.TextValue))
                        .Select(x => Compact(x.TextValue)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var numericUnits = group.Where(x => x.NumericValue.HasValue)
                        .Select(x => x.Unit ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (values.Count > 1 || numericValues.Count > 1 || numericUnits.Count > 1
                        || textValues.Count > 1 || group.Any(x => x.IsConflicted))
                        return new KnowledgeV2ConversationFact
                        {
                            ProductId = latest.ProductId,
                            ObjectId = latest.ObjectId,
                            CompositeObjectScope = latest.CompositeObjectScope,
                            Subject = latest.Subject,
                            Predicate = latest.Predicate,
                            Value = null,
                            TextValue = null,
                            Unit = numericUnits.Count == 1 ? numericUnits[0] : null,
                            Evidence = string.Join("；", group.Select(x => x.Evidence).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()),
                            ObservedAt = latest.ObservedAt,
                            IsConflicted = true
                        };
                    return latest;
                })
                .Take(20)
                .ToList();
        }

        private static string ExtractConversationFactTextValue(string clause, string subject, string predicate)
        {
            if (string.Equals(predicate, "region", StringComparison.OrdinalIgnoreCase))
            {
                var region = Regex.Match(clause ?? string.Empty,
                    @"(?:我|本人|用户)?(?:目前|现在)?(?:在|来自)(?<value>中国大陆|中国|美国|加拿大|日本|韩国|英国|澳大利亚|新加坡|香港|澳门|台湾)");
                return region.Success ? region.Groups["value"].Value : string.Empty;
            }
            if (string.Equals(predicate, "platform", StringComparison.OrdinalIgnoreCase))
            {
                var platform = Regex.Match(clause ?? string.Empty,
                    @"(?:使用|用的是|系统是|平台是|切换到|改用)(?<value>安卓|Android|iOS|iPhone|Windows|MacOS|macOS|鸿蒙|HarmonyOS|Linux|电视|手机|电脑)",
                    RegexOptions.IgnoreCase);
                return platform.Success ? platform.Groups["value"].Value.ToLowerInvariant() : string.Empty;
            }
            return string.Empty;
        }

        private static string NormalizeConversationFactSubject(string value)
        {
            var subject = Regex.Replace(value ?? string.Empty, @"\s+", string.Empty).Trim();
            if (subject.Equals("会员账号", StringComparison.OrdinalIgnoreCase)) return "账号";
            if (subject.Equals("订单金额", StringComparison.OrdinalIgnoreCase)) return "金额";
            if (subject.Equals("购买数量", StringComparison.OrdinalIgnoreCase)) return "数量";
            if (subject.Equals("售价", StringComparison.OrdinalIgnoreCase)) return "价格";
            if (subject.Equals("件数", StringComparison.OrdinalIgnoreCase)) return "数量";
            if (subject.Equals("购买次数", StringComparison.OrdinalIgnoreCase)) return "次数";
            if (subject.Equals("会员等级", StringComparison.OrdinalIgnoreCase)) return "等级";
            if (subject.Equals("注册天数", StringComparison.OrdinalIgnoreCase)) return "注册时长";
            if (subject.Equals("会员天数", StringComparison.OrdinalIgnoreCase)) return "会员时长";
            if (subject.Equals("账号天数", StringComparison.OrdinalIgnoreCase)) return "账号时长";
            if (subject.Equals("电视机", StringComparison.OrdinalIgnoreCase)) return "电视";
            if (Regex.IsMatch(subject, @"^(?:微信|支付宝|抖音|快手|酷狗|QQ|Mac|苹果|iPhone)$", RegexOptions.IgnoreCase)) return "平台";
            if (Regex.IsMatch(subject, @"^(?:安卓|鸿蒙|Android|iOS|Windows|macOS|Linux|HarmonyOS|Mac|苹果|iPhone)$", RegexOptions.IgnoreCase))
                return "平台";
            return subject;
        }

        private static string InferConversationFactPredicate(string text, string subject)
        {
            var value = text ?? string.Empty;
            if (Regex.IsMatch(value, @"退款|退货|退款成功")) return "refund";
            if (Regex.IsMatch(value, @"兼容|不兼容|支持|不支持|适配|不适配")) return "compatibility";
            if (Regex.IsMatch(value, @"付款|支付|已付|未付")) return "payment";
            if (Regex.IsMatch(value, @"开通|激活|启用|停用|禁用")) return "activation";
            if (Regex.IsMatch(value, @"绑定|解绑")) return "binding";
            if (Regex.IsMatch(value, @"登录|登出")) return "login";
            if (Regex.IsMatch(value, @"取消|撤销|关闭订单")) return "cancellation";
            if (Regex.IsMatch(value, @"购买|买了|下单|订购|持有")) return "ownership";
            if (Regex.IsMatch(value, @"过期|失效|到期|有效")) return "validity";
            if (Regex.IsMatch(value, @"缺货|售罄|有货|现货|库存")) return "availability";
            if (Regex.IsMatch(value, @"发货|配送|物流|快递")) return "fulfillment";
            if (Regex.IsMatch(value, @"安装|卸载")) return "installation";
            if (Regex.IsMatch(value, @"使用|运行|能用|不能用")) return "usage";
            if (Regex.IsMatch(value, @"注册时长|注册天数|会员时长|会员天数|账号时长|账号天数")) return "duration";
            if (Regex.IsMatch(value, @"年龄|岁")) return "age";
            if (Regex.IsMatch(value, @"数量|件数|\d+\s*(?:件|个|台|张|份|套)")) return "quantity";
            if (Regex.IsMatch(value, @"等级|级")) return "level";
            if (Regex.IsMatch(value, @"次数|人数")) return "count";
            if (Regex.IsMatch(value, @"余额|金额|积分")) return "amount";
            if (Regex.IsMatch(value, @"版本|系统|平台|安卓|鸿蒙|Android|iOS|Windows|macOS|Linux|Mac|苹果|iPhone|切换到|改用")) return "platform";
            if (Regex.IsMatch(value, @"地区|国家|省份|城市|在.{1,8}(?:美国|中国|日本|加拿大|英国)")) return "region";
            return string.IsNullOrWhiteSpace(subject) ? "statement" : "state";
        }

        private static bool HasCollectiveConversationFactScope(string clause)
        {
            return Regex.IsMatch(clause ?? string.Empty,
                @"(?:都|均|全部|各自|分别|每(?:款|件|个)).{0,20}(?:支持|不支持|兼容|不兼容|适配|可以使用|可以用|能用|可用|开通|激活|绑定|付款|支付|退款|发货|已|未|价格|售价|费用|金额|多少钱|多少|多久|时效|有效期|库存|数量|多少件)");
        }

        internal static string FactStateKey(KnowledgeV2ConversationFact fact)
        {
            if (fact == null) return string.Empty;
            return (fact.ProductId ?? string.Empty) + "|" + Compact(fact.ObjectId) + "|"
                + (fact.CompositeObjectScope ?? string.Empty) + "|" + Compact(fact.Subject) + "|" + Compact(fact.Predicate);
        }

        internal static bool? ExplicitConditionEvidence(string text, string term)
        {
            bool contradictory;
            return ReadConditionEvidence(text, term, out contradictory);
        }

        private static bool? ReadConditionEvidence(string text, string term, out bool contradictory)
        {
            contradictory = false;
            var expected = Regex.Replace(term ?? string.Empty, @"\s+", string.Empty);
            if (expected.Length == 0 || expected.Length > 256) return null;
            var positive = false;
            var negative = false;
            foreach (var clause in CurrentConditionClauses(text))
            {
                foreach (Match hit in Regex.Matches(clause, Regex.Escape(expected), RegexOptions.IgnoreCase))
                {
                    var prefix = clause.Substring(0, hit.Index);
                    var suffix = clause.Substring(hit.Index + hit.Length);
                    // Do not turn a substring of a model/version/quantity into
                    // evidence for a different identifier or value.
                    if (char.IsDigit(expected[0]) && prefix.Length > 0 &&
                        (char.IsDigit(prefix[prefix.Length - 1]) || prefix.EndsWith("."))) continue;
                    if (char.IsDigit(expected[expected.Length - 1]) && suffix.Length > 0 &&
                        (char.IsDigit(suffix[0]) || suffix[0] == '.')) continue;
                    if (Regex.IsMatch(prefix, @"(?:朋友|同事|家人|别人|其他人|其他用户|对方)(?:的|有|是|已|没有|不是|开通|购买|使用){0,5}$"))
                        continue;
                    if (Regex.IsMatch(prefix, @"(?:并非|不是|没有|尚未|未曾|不含|不具备|不支持|不使用|不需要|未|无|非|没|不)(?:有|开通|安装|购买|启用|绑定|激活|满足|拥有)?$")
                        || Regex.IsMatch(suffix, @"^(?:还|尚|仍|现在|目前)?(?:没有|尚未|未开通|未购买|未安装|未启用|未绑定|未激活|未完成|未付款|未支付|未发货|未登录|未授权|未使用|未关闭|未满足|不具备|不存在|已解绑|解绑|已登出|登出|已停用|停用|已禁用|禁用|已卸载|卸载|已失效|已过期|不支持|不兼容|不适用|不可以|不能|无法|不可用|不允许|不提供|缺货|售罄)"))
                    {
                        // Double negation and negated reports are ambiguous.
                        if (Regex.IsMatch(prefix, @"(?:不是没有|并非没有|不是不|并非不|不能说|不代表|不确定)")) continue;
                        negative = true;
                    }
                    else if (HasAffirmativeTerm(clause, expected))
                        positive = true;
                }
            }
            contradictory = positive && negative;
            return positive == negative ? (bool?)null : positive;
        }

        private static readonly Regex NumericCondition = new Regex(
            @"^(?<label>[\p{L}\p{N}_]{1,40})\s*(?<op>>=|<=|==|!=|>|<|≥|≤|不少于|不低于|至少|不超过|至多|最多|大于|小于|等于)\s*(?<value>[+-]?\d+(?:\.\d+)?)\s*(?<unit>[\p{L}%]{0,12})$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Preserve sign, grouping and fractional digits. A regex search must
        // not interpret 20.5 as 5 or 1,200 as 200 when followed by a unit.
        private const string ExactObservedNumber =
            @"(?<![\d.,+\-])(?<value>[+-]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?)(?![\d.,])";

        private static bool IsNonExactNumericObservation(string clause)
        {
            // Keep the structured fact and text fallback paths on the same
            // evidence policy; a threshold or third-party value is not observed.
            return Regex.IsMatch(clause ?? string.Empty,
                @"(?:不是|并非|没有|不到|不足|未满|大于|小于|不少于|不多于|少于|多于|超过|至少|至多|不低于|不超过|以上|以下|以内|左右|大约|约为|要求|门槛|条件|最低|最高|需要|必须|朋友|同事|家人|别人|其他人|第三方|对方)|\d+(?:岁|件|个|台|张|份|套|元|天|月|年)?(?:到|至|[-~～])\d+|[<>≥≤]|!=");
        }

        private static bool TryEvaluateNumericCondition(string text, string atom, out bool? result)
        {
            result = null;
            var condition = NumericCondition.Match(atom ?? string.Empty);
            if (!condition.Success) return false;
            decimal target;
            if (!decimal.TryParse(condition.Groups["value"].Value, NumberStyles.Number,
                CultureInfo.InvariantCulture, out target)) return true;
            var label = condition.Groups["label"].Value;
            var unit = condition.Groups["unit"].Value;
            var pattern = Regex.Escape(label) + @"(?:为|是|[:：=])?"
                + ExactObservedNumber + @"(?<unit>[\p{L}%]{0,12})";
            var observed = new HashSet<decimal>();
            foreach (var clause in CurrentConditionClauses(text).Where(x => !IsNonExactNumericObservation(x)))
            foreach (Match hit in Regex.Matches(clause, pattern, RegexOptions.IgnoreCase))
            {
                if (!string.Equals(unit, hit.Groups["unit"].Value, StringComparison.OrdinalIgnoreCase)
                    || !HasAffirmativeTerm(clause, hit.Value)) continue;
                decimal value;
                if (decimal.TryParse(hit.Groups["value"].Value, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out value))
                {
                    var subject = NormalizeConversationFactSubject(label);
                    if (value < 0 && (subject == "年龄" || subject == "数量" || subject == "件数"))
                        continue;
                    observed.Add(value);
                }
            }
            if (observed.Count != 1) return true;
            var actual = observed.Single();
            switch (condition.Groups["op"].Value)
            {
                case ">=": case "≥": case "不少于": case "不低于": case "至少": result = actual >= target; break;
                case "<=": case "≤": case "不超过": case "至多": case "最多": result = actual <= target; break;
                case ">": case "大于": result = actual > target; break;
                case "<": case "小于": result = actual < target; break;
                case "!=": result = actual != target; break;
                default: result = actual == target; break;
            }
            return true;
        }

        private static string CombinedConditionEvidence(KnowledgeV2Query query)
        {
            if (query == null) return string.Empty;
            return (query.CurrentConditionEvidence ?? BuildCurrentConditionEvidence(query.Original)) + "；" + (query.ConditionEvidence ?? string.Empty);
        }

        private static bool ScopeTermMatches(string term, KnowledgeV2Query query, bool requireAffirmative = false)
        {
            term = (term ?? string.Empty).Trim();
            if (term.Length == 0 || query == null) return false;

            if (term.StartsWith("of:", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(term, @"&&|\|\|"))
            {
                var objectValue = EvaluateObjectNumericCondition(query, term);
                return requireAffirmative ? objectValue == true : objectValue != false;
            }
            if (term.StartsWith("opath:", StringComparison.OrdinalIgnoreCase))
            {
                var pathValue = EvaluateExplicitDependencyPath(query, term);
                return requireAffirmative ? pathValue == true : pathValue != false;
            }
            if (term.StartsWith("orel:", StringComparison.OrdinalIgnoreCase)
                || term.StartsWith("oprop:", StringComparison.OrdinalIgnoreCase))
            {
                var relationValue = EvaluateExplicitObjectRelation(query, term);
                return requireAffirmative ? relationValue == true : relationValue != false;
            }
            if (term.StartsWith("cmp:", StringComparison.OrdinalIgnoreCase)
                || term.StartsWith("ocmp:", StringComparison.OrdinalIgnoreCase))
            {
                var comparisonValue = term.StartsWith("ocmp:", StringComparison.OrdinalIgnoreCase)
                    ? EvaluateObjectComparison(query, term) : EvaluateProductComparison(query, term);
                return requireAffirmative ? comparisonValue == true : comparisonValue != false;
            }
            if (term.StartsWith("expr:", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(term, @"&&|\|\||并且|而且|以及|或者|\s且\s|\s或\s|^(?:同时满足|必须满足|仅当|仅限于)"))
            {
                var explicitExpression = term.StartsWith("expr:", StringComparison.OrdinalIgnoreCase);
                var expression = explicitExpression ? term.Substring(5)
                    : Regex.IsMatch(term, @"&&|\|\|") ? term : TryExtractNaturalConditionExpression(term);
                if (string.IsNullOrWhiteSpace(expression)) return !requireAffirmative;
                var value = new ScopeExpressionParser(expression, query).Evaluate();
                // Exclusion is fail-closed even when its expression is unknown.
                return requireAffirmative ? value == true : value != false;
            }

            if (IsCommerceScope(term))
                return !string.IsNullOrWhiteSpace(query.VerifiedCommerceScope)
                    && string.Equals(term, query.VerifiedCommerceScope, StringComparison.OrdinalIgnoreCase);

            if (!Regex.IsMatch(term, @"^(?:intent|predicate|subject|entity|product|syn|on)[:=]", RegexOptions.IgnoreCase))
            {
                var naturalExpression = TryExtractNaturalConditionExpression(term);
                if (!string.IsNullOrWhiteSpace(naturalExpression))
                {
                    var naturalValue = new ScopeExpressionParser(naturalExpression, query).Evaluate();
                    return requireAffirmative ? naturalValue == true : naturalValue != false;
                }
                var ambiguousProducts = ExtractProductIds(term);
                if (ambiguousProducts.Count > 1 && !HasCollectiveConversationFactScope(term))
                    return !requireAffirmative;
                var objectRefs = ExtractNamedObjectReferences(term);
                var repeatedObjectKind = objectRefs.Select(x => x.Split(':')[0])
                    .GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);
                if (repeatedObjectKind && !HasCollectiveConversationFactScope(term))
                    return !requireAffirmative;
                if (IsUnsafeNaturalCondition(term) || Regex.IsMatch(term, @"[()（）]|除非|但不包括|但排除|除外条件|否则"))
                    return !requireAffirmative;
            }

            var lower = term.ToLowerInvariant();
            if (lower.StartsWith("intent:") || lower.StartsWith("intent="))
                return string.Equals(NormalizeIntent(term.Substring(7)), NormalizeIntent(query.Intent), StringComparison.OrdinalIgnoreCase);
            if (lower.StartsWith("predicate:") || lower.StartsWith("predicate="))
            {
                var split = term.IndexOfAny(new[] { ':', '=' });
                return split >= 0 && string.Equals(
                    NormalizePredicate(term.Substring(split + 1)),
                    NormalizePredicate(query.Predicate),
                    StringComparison.OrdinalIgnoreCase);
            }
            if (lower.StartsWith("subject:") || lower.StartsWith("subject="))
            {
                var split = term.IndexOfAny(new[] { ':', '=' });
                return split >= 0 && TextSimilarity(term.Substring(split + 1), query.Subject) >= 0.86;
            }
            if (lower.StartsWith("entity:") || lower.StartsWith("entity="))
            {
                var split = term.IndexOfAny(new[] { ':', '=' });
                var expected = split >= 0 ? Compact(term.Substring(split + 1)) : string.Empty;
                return expected.Length > 0 && (query.Entities ?? new List<string>())
                    .Select(Compact)
                    .Any(x => x == expected && (!requireAffirmative || HasAffirmativeTerm(query.CurrentConditionEvidence ?? BuildCurrentConditionEvidence(query.Original), term.Substring(split + 1))));
            }
            if (lower.StartsWith("product:") || lower.StartsWith("product="))
            {
                var split = term.IndexOfAny(new[] { ':', '=' });
                var expected = split >= 0 ? Compact(term.Substring(split + 1)) : string.Empty;
                return expected.Length > 0 && (query.Entities ?? new List<string>())
                    .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    .Select(x => Compact(x.Substring("product:".Length)))
                    .Any(x => x == expected);
            }

            var compact = Compact(term);
            if (compact.Length == 0) return false;
            bool? comparison;
            var conditionEvidence = CombinedConditionEvidence(query);
            if (TryEvaluateNumericFactCondition(query, term, string.Empty, out comparison))
                return requireAffirmative ? comparison == true : comparison != false;
            if (TryEvaluateNumericCondition(conditionEvidence, term, out comparison))
                return requireAffirmative ? comparison == true : comparison != false;
            if (term.StartsWith("syn:", StringComparison.OrdinalIgnoreCase)
                || term.StartsWith("on:", StringComparison.OrdinalIgnoreCase))
            {
                var value = EvaluateConditionAtom(query, term);
                return requireAffirmative ? value == true : value != false;
            }
            if (requireAffirmative)
                return EvaluateConditionAtom(conditionEvidence, term) == true;
            var evidence = Compact(conditionEvidence
                + " " + (query.Subject ?? string.Empty)
                + " " + (query.Intent ?? string.Empty)
                + " " + (query.Predicate ?? string.Empty)
                + " " + string.Join(" ", query.Entities ?? new List<string>()));
            if (evidence.Contains(compact)) return true;
            return compact.Length >= 4 && TextSimilarity(term, query.CurrentConditionEvidence ?? BuildCurrentConditionEvidence(query.Original)) >= 0.86;
        }

        internal static bool HasAffirmativeTerm(string text, string term)
        {
            // Positive scope conditions require explicit wording in the query,
            // not a fuzzy match against inferred subject/intent or joined entities.
            // Preserve punctuation and decimal points; do not turn "没有X" into X.
            var source = Regex.Replace(text ?? string.Empty, @"\s+", string.Empty);
            var expected = Regex.Replace(term ?? string.Empty, @"\s+", string.Empty);
            if (expected.Length == 0) return false;
            var occurrences = Regex.Matches(source, Regex.Escape(expected), RegexOptions.IgnoreCase);
            if (occurrences.Count == 0) return false;
            foreach (Match occurrence in occurrences)
            {
                var prefix = source.Substring(0, occurrence.Index);
                if (Regex.IsMatch(prefix, @"(?:并非|不是|没有|未曾|尚未|不具备|不含|不支持|不使用|不需要|未|无|非|没|不)(?:[\u4e00-\u9fffA-Za-z0-9]{0,3})$", RegexOptions.IgnoreCase))
                    return false;
                // Suffix negation and uncertainty are also evidence of absence,
                // not proof of a positive condition. Restrict to the same clause.
                var suffix = source.Substring(occurrence.Index + occurrence.Length);
                if (Regex.IsMatch(suffix, @"^(?:还|尚|仍|现在|目前)?(?:没有|尚未|未开通|未购买|未安装|未启用|未绑定|未激活|未完成|未满足|未付款|未支付|未发货|未登录|未授权|未使用|未关闭|未满足|不具备|不存在|已解绑|解绑|已登出|登出|已停用|停用|已禁用|禁用|已卸载|卸载|已失效|已过期|不支持|不兼容|不适用|不可用)", RegexOptions.IgnoreCase))
                    return false;
                if (Regex.IsMatch(prefix, @"(?:是否|有没有|能否|假如|假设|如果|不确定|不知道|想确认)(?:[\u4e00-\u9fffA-Za-z0-9]{0,3})$", RegexOptions.IgnoreCase))
                    return false;
                // A numeric condition must not match a suffix of a larger number.
                if (char.IsDigit(expected[0]) && occurrence.Index > 0
                    && (char.IsDigit(source[occurrence.Index - 1]) || source[occurrence.Index - 1] == '.'))
                    return false;
                if (char.IsDigit(expected[expected.Length - 1]) && suffix.Length > 0
                    && (char.IsDigit(suffix[0]) || suffix[0] == '.'))
                    return false;
            }
            return true;
        }

        private static string Signature(IEnumerable<string> values, int max, bool preserveDigits)
        {
            return string.Join(",", (values ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                // Scope identifiers and conditions retain punctuation (decimal
                // points, version separators, commerce-scope keys).
                .Select(x => (x ?? string.Empty).Trim().ToLowerInvariant())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .Take(max).Select(x => x.Length + ":" + x));
        }

        internal static List<string> ExtractNamedObjectReferences(string text)
        {
            return NamedObjectReference.Matches(text ?? string.Empty).Cast<Match>()
                .Select(x => x.Groups["key"].Value.Trim() + ":"
                    + x.Groups["value"].Value.Trim().ToLowerInvariant())
                .Where(x => x.Length > 2 && x.Length <= 64)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal static List<string> ExtractProductIds(string text)
        {
            text = text ?? string.Empty;
            var result = new List<string>();
            var labeled = Regex.Matches(
                text,
                @"(?:(?:商品|产品)\s*(?:ID|编号|编码)|宝贝\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[""']?\s*[:：=#]?\s*[""']?(\d{8,20})(?!\d)",
                RegexOptions.IgnoreCase);
            result.AddRange(labeled.Cast<Match>()
                .Where(x => x.Groups.Count > 1 && x.Groups[1].Success)
                .Select(x => x.Groups[1].Value));

            var urls = Regex.Matches(
                text,
                @"(?:item\.taobao\.com/item\.htm|detail\.tmall\.com/item\.htm)[^\s<>""']*[?&]id=(\d{8,20})|item\.jd\.com/(\d{8,20})\.html|[?&](?:itemId|productId|goods_id|goodsId)=(\d{8,20})(?:[&#\s""']|$)",
                RegexOptions.IgnoreCase);
            foreach (Match match in urls)
            {
                for (var group = 1; group < match.Groups.Count; group++)
                {
                    if (!match.Groups[group].Success) continue;
                    result.Add(match.Groups[group].Value);
                    break;
                }
            }

            return result.Where(x => Regex.IsMatch(x ?? string.Empty, @"^\d{8,20}$"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static string NormalizeEntity(string value)
        {
            if (string.Equals(value, "电视机", StringComparison.OrdinalIgnoreCase)) return "电视";
            if (string.Equals(value, "自己号", StringComparison.OrdinalIgnoreCase)) return "账号";
            if (string.Equals(value, "tv", StringComparison.OrdinalIgnoreCase)) return "TV";
            return (value ?? string.Empty).Trim();
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            return Math.Max(0, Math.Min(1, value));
        }
    }
}
