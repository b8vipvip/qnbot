# Knowledge Center V2 / Local Knowledge Engine V2

最后更新：2026-12-06

## 2026-12-06 verified baseline / 当前验证基线

- Source SHA: `65d096d0be0e8e39e64857ff766a6320e85209bc`; stable release `bot-v1.1.6072`.
- Product-scoped recall builds the product candidate intersection before scanning broad Intent/Predicate/Entity/Ngram postings. A single-product query also retains unscoped generic knowledge; multi-product queries use product-scope intersection. The unscoped set participates in snapshot Copy-on-Write and incremental add/remove/replace paths.
- Image knowledge rules are line-OR / pipe-AND. OCR fallback preserves each recognized OCR line as a separate OR alternative and sanitizes OCR-provided separators so plain OCR text cannot inject rule operators.
- Exact-SHA API CI run `47638049696` and Windows x64 run `47638049867` both passed for the same source SHA. API Fast Gate: 2,533 passed / 70 skipped; Full Gate: 206 + 72 passed. WPF UI drag/scroll/preview acceptance, image/OCR lifecycle, SQLite crash recovery, multi-shop cold-start and complete package verification/upload passed.
- 50,001-record SQLite stress (latest x64 run): write `2,109ms`; cold reload + model conversion + index rebuild + recall P95 `1,539.9ms` (SQLite read `497.3ms`, row conversion `406.4ms`, index build `890.3ms`, recall `0.043ms`); 181.7-second soak, 31,000 recalls, maximum hot-recall P95 `0.15ms`; retained heap during load `112,251,624 bytes`; post-soak heap delta `657,296 bytes`; private-memory delta `-60,035,072 bytes`; handles delta `-26`.
- Concurrent multi-shop cold start: four isolated shops, 20,004 total records; wall time `1,891.8ms`; slowest shop build `275.0ms`; aggregate peak working set `721,035,264 bytes`; aggregate peak private bytes `674,537,472`; peak normalized CPU `102.8%` (approximately one fully utilized logical CPU; sampling can slightly exceed 100%); aggregate CPU time `2,140.6ms`.
- Snapshot publication fence rejects stale corpus generations; SQLite before-commit crash rolls back the mutation/receipt/revision together, while after-commit process termination preserves the committed set. Real two-device/store acceptance still requires independent current device samples; CI comparator fixtures validate both expected pass and fail cases.
- The latest `1.54s` cold reload/conversion/index build/recall metric is separate from hot-query latency. The documented hot-query target `P95 <= 50ms` is met by the `0.15ms` measured soak result. Remaining cold-path cost is concentrated in index construction.

## 目标

Knowledge Center V2 用于替换旧的“问答列表 + 全量相似度扫描 + 单独可靠度策略 + Memory Engine v1”运行时知识决策方式。

本次重构的核心目标：

- 保留现有知识数据，但不保留旧检索架构；
- 将知识从“问题文本”升级为结构化业务事实；
- 买家消息不得触发定时全量索引重建；
- 热查询目标 `P95 <= 50ms`；
- 明确问题优先使用当前消息，Working Memory 只补全缺失主体；
- 只有相同 `Subject + Predicate` 的事实才参与冲突判断；
- AI 整理的合格新增/修改直接保存为 active；不完整证据、范围冲突或高风险内容由自动门禁拒绝/跳过，不设置人工确认入库环节；
- V2 无法证明本地直答时，继续兼容现有 Smart Reply / AI 链路。

## 数据模型

V2 使用 `KnowledgeV2Record` 作为知识基本单元：

```text
Id
Type
Title
Intent
Subject
Predicate
Entities[]
Aliases[]
Answer
ShortAnswer
Conditions[]
Exclusions[]
RequiredContext[]
ProductIds[]
RiskLevel
SourceType / SourceId
Authority
Confidence
UseCount
AcceptedCount
CorrectionCount
WithdrawCount
Enabled
Status
CreatedAt / UpdatedAt / LastVerifiedAt
```

典型示例：

```text
Title: 电视会员是什么
Intent: capability
Subject: 示例音频应用/电视/会员
Predicate: membership_type
Entities: 示例音频应用, 电视, 会员
Aliases: 这个是电视会员吗, TV版会员吗
Answer: ...
```

“电视会员是什么”和“电视会员在哪里买”即使包含相同实体，也因为 `Predicate` 分别为 `membership_type` 与 `purchase_channel`，不会进入同一个事实冲突池。

## 持久化

每个店铺拥有独立 SQLite 数据库：

```text
<shop knowledge root>/knowledge-center-v2.db
```

表：

- `KnowledgeV2RecordRow`
- `KnowledgeV2MetaRow`

Knowledge Engine V2 是唯一知识事实源。客户端启动不会读取 `KnowledgeBaseJson`，不会执行 V1→V2 自动迁移，也不会向旧存储镜像写入。没有 V2 数据库时只初始化当前店铺的空 V2 SQLite；需要恢复数据时，只接受 Knowledge V2 完整包。旧版 FAQ 数据模型、旧版检索、旧版自动回复和旧版同步协议均不再编译或运行。

## 索引

运行时 Snapshot 常驻内存，包含：

- Exact Index
- Intent Index
- Predicate Index
- Entity Index
- 中文 2-gram Index

检索过程：

```text
消息理解
  -> Exact / Predicate / Intent / Entity / Ngram 召回
  -> 候选集合（限制规模）
  -> 结构化精排
  -> 冲突 / 风险 / 可信度判断
  -> Local Direct 或兼容 AI 链路
```

与 Memory Engine v1 不同，查询不再对全部知识逐条执行策略文件读取与全表 Score。

Snapshot 没有“10 分钟过期后自动全量重建”的时间过期规则。普通启用知识的新增/编辑通过 `KnowledgeEngineV2.Service.Incremental.cs` 对当前店铺 Snapshot 做原子增量更新：先复制当前完整 Snapshot、只删除/增加该知识对应的索引 posting，再一次性替换 Snapshot 引用，因此并发买家查询只会看到更新前或更新后的完整状态。删除、停用和完整包替换等结构性操作才使 Snapshot 失效并在后台/下次预热时重建。

## Working Memory

Working Memory 只作为指代补全器：

```text
当前明确消息 > 当前消息实体 > Working Memory > 更早历史
```

只有“这个呢”“能用吗”“怎么弄”等缺少完整主体的消息才允许使用最近明确的 Subject / Predicate / Intent / Entities 补全。

如果买家当前消息已经明确包含新主体，例如“手机会员多少钱”，旧会话中的“电视”上下文不得覆盖当前消息。

## 冲突定义

冲突 FactKey：

```text
Compact(Subject) + "|" + Predicate
```

只有 FactKey 相同且答案存在实质差异时才标记冲突。

例如：

```text
电视会员 | feature_support | 支持K歌
电视会员 | feature_support | 不支持K歌
```

属于冲突。

下面两条不属于冲突：

```text
电视会员 | membership_type
电视会员 | purchase_channel
```

学习候选不参与生产事实冲突统计，避免未批准建议把正常 active 知识错误标成冲突。

## 学习候选

旧人工回复/会话学习事件仍可作为数据来源。AI 整理出的新增/修改知识默认直接写入 Knowledge V2，状态为 `active`、`Enabled=true`，保存后立即更新检索索引，不再经过人工“确认/入库”步骤。

自动学习仍保留机器证据门禁：新增知识必须有真实买家问题消息ID、真人客服回复消息ID、稳定语料指纹，并通过风险、范围、实体、数字和极性校验；修订必须匹配目标知识ID、旧答案和源版本。历史聊天导入未达到证据、范围或置信度门槛的记录直接跳过，不写入待确认队列。高风险知识即使已保存，也不会绕过运行时风险门禁。

旧版本遗留的 `candidate / learning_candidate` 记录仅作为停用状态兼容。可在知识记录中筛选“已停用”，直接将状态改为“正常使用”启用；启用仍会校验版本和图片证据，不伪造人工确认或提高原有可信度。

## 运行模式

设置页提供：

- `production`
- `shadow`

Production：满足结构化高置信条件的知识可以本地直答。

Shadow：V2 仍执行解析、召回、精排和决策，但不直接发送，继续走兼容回复链路，适合上线前比较。

店铺设置键：

```text
knowledge.engine_v2.enabled
knowledge.engine_v2.mode
knowledge.engine_v2.direct_threshold
knowledge.engine_v2.min_confidence
```

设置通过店铺隔离的 `ShopScopedSettingsStore` 保存，并在运行时做短期内存缓存；不在每个候选知识评分时重复读取和解密配置文件。

## 运行时接入

`KnowledgeEngineV2RuntimeBridge.TryHandleAsync` 由唯一的 `BuyerStreamingReplyPipeline.ProcessTextBurstStreamingAsync` 显式调用，且发生在 AI 生成之前：

```text
BuyerMessageBurstCoordinator
  -> BuyerStreamingReplyPipeline（唯一文本回复入口）
      -> Knowledge Engine V2.TryHandleAsync
          -> 高置信本地答案：直接进入安全发送链路并终结本轮
          -> 无法证明 / V2关闭 / 订单流程：返回 false
      -> Smart Reply / AI 生成链路
```

V1 Memory Engine、V1 embedding retriever、V1 contextual reply、V1 KnowledgeBaseEntry 模型和相关 UI/编译入口已从客户端删除。现在由 BuyerStreamingReplyPipeline 显式调用 Knowledge Engine V2，避免多个检索包装器竞争同一个消息处理入口。

本地答案发送仍必须经过：

- 自动回复开关；
- 当前任务有效性检查；
- 并发相关性门控；
- 目标买家确认；
- `SendTextWithRetryAsync`；
- Bot 消息后缀；
- 发送回显与失败诊断。

因此知识检索重构不会绕过既有发送安全边界。

## Knowledge Center V2 UI

### 客户端使用帮助

客户端在 `设置 → 知识库` 以及 Knowledge Center V2 顶部都提供 `使用帮助`。帮助窗口为只读内容，覆盖首次配置、字段填写、回复工作原理、学习/质量/修订/治理、备份和常见排查，不会修改知识或店铺设置。完整文字版见 `docs/KNOWLEDGE_CENTER_V2_USER_HELP.md`。

旧知识中心显示层由 V2 Shell 替换，新一级导航：

```text
知识
商品知识
流程
学习
冲突
测试台
导入导出
设置
```

### 知识 / 商品知识 / 流程 / 学习

使用结构化三栏管理方式，编辑字段包含：

- 类型
- Intent
- Subject
- Predicate
- Entities
- Aliases
- 标准答案 / 简短答案
- 适用条件 / 排除条件 / 必要上下文
- 商品 ID
- 风险等级
- 可信度 / 权威度
- Enabled / Status

### 冲突

按 FactKey 展示冲突组，可：

- 保留所选答案并停用其他冲突记录；
- 将其余记录转为学习候选。

### 测试台

显示独立耗时：

```text
ParseMs
RecallMs
RankMs
DecisionMs
TotalMs
```

同时展示：

- Intent
- Subject
- Predicate
- Entities
- Working Memory 是否参与
- 候选数量
- Top Matches
- FactKey
- 是否本地直答
- 拒绝原因

支持 30 次热查询性能测试并计算 P50 / P95 / MAX。单次测试与性能循环都在后台 Task 中运行，不阻塞 WPF UI 线程。

### 导入导出

V2 完整包包含：

- 全部结构化知识；
- V2 运行设置；
- Schema Version。

导入完整包前会自动在 V2 数据目录下创建 JSON 备份。

也支持只导出结构化知识，以及导入/恢复 Knowledge V2 完整包。

## 性能目标

当前阶段目标：

```text
约 800 条知识：热查询 P95 <= 50ms
普通明确问题本地决策：尽量 <= 30ms
普通启用知识新增/编辑：增量 Snapshot 更新时间 <= 100ms
买家消息：不得承担定时全量索引重建
UI 测试：不得在 WPF 主线程同步执行完整检索/性能循环
```

测试台的单次检索和 30 次性能测试均在后台 Task 中执行。

## V2-only 运行与数据边界

1. `KnowledgeEngineV2Repository` 是唯一知识事实源，按稳定 `ShopKey` 隔离。
2. 新安装只初始化 V2 SQLite，不读取或导入旧版问答 JSON。
3. 已有 V2 数据库继续原位使用；数据库 schema 只允许 V2 内部升级，不触发旧格式回填。
4. 备份恢复只接受 V2 完整包或本店 V2 云同步数据。
5. V1 FAQ 模型、V1 检索、V1 策略镜像、V1 云同步协议和运行时兜底均已退役，不提供兼容开关。
6. 历史聊天整理、智能导入、人工纠正、反馈和云同步都必须在精确 ShopKey 作用域内写入 V2。
7. 生产验收关注 V2 检索、Working Memory、条件/风险门禁、索引增量更新、自动学习证据链、跨店隔离和崩溃恢复。
