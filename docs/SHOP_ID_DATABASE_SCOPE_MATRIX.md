# ShopId 数据库租户与 RuntimePrincipalId 字段矩阵

> 审计批次：2026-12-24（基于 master 提交 b61408b174ba）
>
> 本文只记录已从当前 master 建表/迁移代码核实的语义，不把历史列名当作规范命名。未列入的表仍需继续盘点，特别是订单、店铺画像及其它插件模块。此文不是数据库迁移方案，不授权直接改列名或改写线上数据。

## 唯一身份模型

- **ShopId**：一个店铺唯一的、非秘密的业务租户身份。HTTP 规范头为 `X-Shop-Id`；历史 `X-Shop-Key` 是同一 ShopId 的兼容头。
- **ShopAccessKey**：高熵 bearer 凭据，只用于 Authorization。它的哈希存储在历史列 `shop_key_hash`；该列不是 ShopId。
- **RuntimePrincipalId**：`client_tokens.id` 中专供运行时授权的内部主体 ID。它不是 ShopId，也不是 ShopAccessKey。
- **Owner/Parent ClientId**：授权管理关系中的父级客户端 ID。它与运行时子主体 ID 不同。
- **tenant_id**：Knowledge V2 内部代理主键，通过 tenants 表的 ShopId 唯一映射到一个店铺。

禁止把以上身份合并为同一个字符串，也禁止根据 `shop_key`、`client_id` 这样的列名推断其语义。

## 已确认的持久化映射

| 表 / 表族 | 主键或唯一约束 | ShopId 存储位置 | RuntimePrincipalId / ClientId | 语义和约束 |
|---|---|---|---|---|
| `bot_shop_authorizations` | `shop_key_hash` PK；`shop_identity_key` UNIQUE；`runtime_client_id` UNIQUE | `shop_identity_key` | `runtime_client_id` FK → `client_tokens.id`；`legacy_client_id` 为迁移兼容字段 | `shop_key_hash` 是 ShopAccessKey 哈希；每个 ShopId 只能关联一个运行时主体，每个主体只能关联一个 ShopId。 |
| `bot_shop_authorization_candidates` / `bot_shop_authorization_migration_conflicts` | `shop_identity_key` PK | `shop_identity_key` | 候选表中的 `runtime_client_id` 是待确认主体；冲突表保存候选 ID 列表 | 授权迁移候选与冲突隔离，不是已授权关系。 |
| `bot_client_shop_binding` | `(client_id, shop_key)` PK | 历史列 `shop_key` | `client_id` 是父级/Owner ClientId；`runtime_client_id` 是运行时子主体 | 这里的 `shop_key` 是 ShopId，绝不是密钥。不能把 `client_id` 误认作 ShopId。 |
| `bot_client_shop_binding_history` | `(client_id, shop_key)` PK | 历史列 `shop_key` | `client_id` 是父级/Owner ClientId；`runtime_client_id` 是运行时主体 | 绑定历史记录，身份语义同上。 |
| `bot_knowledge_v2_tenants` | `tenant_id` PK；`shop_key` UNIQUE | 历史列 `shop_key` | 不直接存主体 ID | `tenant_id` 是代理主键；`shop_key` 实际是 ShopId。 |
| `bot_knowledge_v2_tenant_clients` | `(tenant_id, client_id)` PK | 通过 `tenant_id → tenants.shop_key` | `client_id` FK → `client_tokens.id` | 把一个 ShopId 租户与可访问的运行时主体关联。 |
| `bot_knowledge_v2_tenant_devices` | `(tenant_id, device_id)` PK | 通过 `tenant_id` | `registered_client_id` FK → `client_tokens.id` | 设备登记在 ShopId 租户下，并记录首次注册的运行时主体。 |
| Knowledge V2 旧版 `bot_knowledge_v2_upload/device/feedback/revision_*` | 多为 `(client_id, shop_key, ...)` 复合键 | 历史列 `shop_key` | `client_id` FK → `client_tokens.id` | `shop_key` 是 ShopId；这些是 token-local/兼容数据表。不要与 tenant_id 主表混为一谈。 |
| `bot_knowledge_v2_state` / `bot_knowledge_v2_delta` / `bot_knowledge_v2_backups` | 多以 `client_id` 为键 | 无显式 ShopId 列 | `client_id` FK → `client_tokens.id` | 通过运行时主体与授权表的唯一 ShopId 映射间接隔离。必须保留该唯一映射不变量。 |
| `bot_client_bot_enabled` | `client_id` PK | `shop_key` | `client_id` FK → `client_tokens.id` | `shop_key` 是 ShopId；状态行按运行时主体保存。 |
| `bot_web_ai_model_settings` | `client_id` PK | 无显式 ShopId 列 | `client_id` FK → `client_tokens.id` | 通过运行时主体与 ShopId 的一对一授权映射隔离；不是全局共享设置。 |
| `bot_store_rule_state` | `client_id` PK | 无显式 ShopId 列 | `client_id` FK → `client_tokens.id` | 与 AI 模型设置相同，路由层必须先校验主体绑定的 ShopId。 |
| `bot_message_processing_traces` | `id` PK；`(client_id,event_id)` UNIQUE | `shop_key` | `client_id` FK → `client_tokens.id` | `shop_key` 是 ShopId；唯一事件 ID 仍以运行时主体为作用域。 |
| `ai_request_records` | `id` PK | `shop_key` | `client_id` | `shop_key` 是 ShopId；`client_id` 是请求运行时主体。 |
| `bot_web_image_knowledge` | `id` PK；`(client_id,shop_key,image_sha256)` UNIQUE | `shop_key` | `client_id` FK → `client_tokens.id` | 图片去重必须在主体 + ShopId + SHA-256 范围内；不能退化为全局按 client_id 去重。 |
| `bot_web_image_knowledge_sync_state` | `(client_id,shop_key)` PK | `shop_key` | `client_id` FK → `client_tokens.id` | 增量游标按主体与 ShopId 双重隔离。 |
| `bot_web_image_knowledge_tombstones` | `(client_id,shop_key,id)` PK | `shop_key` | `client_id` FK → `client_tokens.id` | 删除回执/墓碑按主体与 ShopId 双重隔离。 |
| `bot_web_image_upload_sessions` | `(client_id,shop_key,upload_id)` PK | `shop_key` | `client_id` FK → `client_tokens.id` | `shop_key` 是 ShopId；请求创建接口已支持 `shop_id` 与旧 `shop_key` 双字段冲突校验。 |
| `bot_web_image_upload_chunks` | `(client_id,shop_key,upload_id,offset_bytes)` PK | `shop_key` | `client_id` 复合外键关联上传会话 | 分块内容不能跨 ShopId 会话写入。 |
| `bot_conditional_business_advice` / `_events` | 主表 `(shop_key,scope_hash)` PK；事件表有自增 ID | `shop_key` | 事件 `client_id` 为运行时主体 | 主键中的 `shop_key` 是 ShopId，不是 ShopAccessKey。 |
| `bot_conversation_reads` | `(client_id,seller,buyer)` PK | 无显式 ShopId 列 | `client_id` FK → `client_tokens.id` | 通过主体的一对一 ShopId 映射间接隔离；这是需要继续核验唯一映射与历史数据的隐式作用域表。 |

## 审计发现与风险

1. 同一列名 `client_id` 在不同表的业务角色不同：绑定表的 `client_id` 是父级 Owner ClientId；大多数 runtime 表的 `client_id` 是 RuntimePrincipalId。不能全局替换或统一改名。
2. `shop_key` 在大多数业务表、查询参数、响应兼容字段中表示 ShopId；但 `bot_shop_authorizations.shop_key_hash` 表示 ShopAccessKey 哈希；admin create/rotate 响应中的一次性 `shop_key` 是 ShopAccessKey 旧别名。
3. 部分设置表没有显式 ShopId 列，依赖 `runtime_client_id UNIQUE` 与 `shop_identity_key UNIQUE` 的一对一关系。若以后放宽为一个 ShopId 多个运行时主体，必须先迁移这些表的租户键，否则会出现跨设备数据断层或合并。
4. Knowledge V2 同时存在旧的 `(client_id, shop_key)` token-local 表和新的 `tenant_id` 租户表。迁移、回滚、游标、回执、设备注册都必须保留来源主体和 ShopId 关系。
5. 图片知识数据、同步状态、墓碑和分块上传会话使用显式 `(client_id, shop_key)` 复合范围。图片知识保存/同步/旧数据迁移请求体已支持 `shop_id` 与旧 `shop_key` 一致性校验（PR #751）；分块上传创建端点同样支持双字段。普通 Bot Web 对话同步请求体在 PR #754 中增加 `shop_id`、旧字段兼容及冲突拒绝。历史 SQL 列仍保留。
6. 本矩阵覆盖已审阅的核心授权、绑定、知识、Bot 开关、AI 设置、规则、消息追踪、AI 请求、图片、分块上传和条件业务建议模块；不代表全仓库所有表已经完成盘点。人工交接、消息回显和云备份已补入；订单、店铺画像、消息回显以外的回显日志、其它插件模块仍需逐表加入。

## 变更纪律

- 不直接重命名历史 SQLite 列 `shop_key`、`shop_key_hash`、`client_id` 或 `runtime_client_id`。
- 任何新 schema 优先使用 `shop_id`、`shop_access_key_hash`、`runtime_client_id` 等无歧义字段。
- 兼容迁移必须双读/双写、拒绝冲突，并验证旧版本客户端和备份恢复路径。
- 任何数据库迁移都必须另建版本化迁移任务、备份/回滚测试和多店铺隔离测试；不能夹带在语义审计重命名里。

## 追加核实：消息、人工交接与云备份

| 表 / 表族 | 主键或唯一约束 | ShopId 存储位置 | RuntimePrincipalId / ClientId | 语义和约束 |
|---|---|---|---|---|
| `bot_messages` / `bot_commands` | 消息 `(client_id,message_key)` UNIQUE；命令自增 ID | 无显式 ShopId 列 | `client_id` FK → `client_tokens(id)` | Web Console 消息与命令队列按运行时主体隔离；依赖主体与 ShopId 的唯一映射。 |
| `wecom_handoff_tickets` | `ticket_id` PK | 无显式 ShopId 列 | `client_id` 是运行时主体；命令表 `claim_client_id` 是领取主体 | 企业微信人工交接票据/命令通过主体关联；工单本身没有显式 ShopId 列。 |
| `bot_client_data_backups` | `client_id` PK | 无显式 ShopId 列 | `client_id` FK → `client_tokens(id)` | 云备份元数据按运行时主体保存；Bot 本地备份清单显式写 ShopId 并保留旧 shopKey 同值别名，二者是不同层次的隔离。 |
| `bot_client_state` | `client_id` PK | 无显式 ShopId 列 | `client_id` FK → `client_tokens(id)` | Bot Web 状态快照按 RuntimePrincipalId 保存；`/api/runtime/v1/bot-web/sync` 在写状态前验证请求 ShopId 与授权主体一对一映射。 |
| `bot_messages` | `(client_id,message_key)` UNIQUE | 无显式 ShopId 列 | `client_id` FK → `client_tokens(id)` | 对话消息/附件按 RuntimePrincipalId 保存；同步入口先校验请求 ShopId 与主体映射。消息自然键不包含 ShopId，不能跨主体复用。 |
| `bot_commands` | 自增 `id` PK | payload 内可携带历史 ShopId 字段 | `client_id` FK → `client_tokens(id)`；payload 中另有设备 ID | 命令按 RuntimePrincipalId 排队；知识命令出队时还核对 payload ShopId 与当前授权 ShopId 及注册设备 ID。 |

这三组表补入后，人工交接、消息回显和云备份已完成核心入口的 schema 核实；订单、店铺画像、其它插件模块仍需逐表加入。

## 2026-12-24 追加核实：Bot Web 消息同步主体边界

`bot_web_console.py` 的建表与路由核实：

- `bot_client_state` 以 `client_id` 为主键，状态同步入口在写入前通过授权映射核对请求 `shop_id`，该列代表 RuntimePrincipalId，不是 ShopId。
- `bot_messages` 使用 `UNIQUE(client_id,message_key)`，消息正文及附件按 RuntimePrincipalId 隔离；当前 schema 没有显式 ShopId 列。同步入口验证请求 ShopId 与该主体的唯一授权映射后才接收消息。
- `bot_commands` 以自增 ID 为主键并通过 `client_id` 归属主体。知识 V2 命令另核对 payload 中的 ShopId 与授权映射、设备 ID；不得只凭命令 ID 或 seller 昵称选择店铺。
- `bot_conversation_reads` 使用 `(client_id,seller,buyer)` 主键，没有显式 ShopId 列，依赖 Web 登录会话所绑定的 RuntimePrincipalId 与 ShopId 唯一关系。未来若允许一个 ShopId 关联多个 RuntimePrincipalId，必须单独迁移此表租户键。

本次只补充语义矩阵，不改变任何表、索引、主键、外键或历史数据。以上映射依赖当前授权表的 `shop_identity_key UNIQUE` 与 `runtime_client_id UNIQUE` 不变量；不能将它们视为永久无需迁移的架构设计。



## 2026-12-24 追加核实：订单事件、自动发货游标与回执认领

| 存储 / 组件 | 主键或唯一约束 | ShopId 存储位置 | RuntimePrincipalId / ClientId | 语义和约束 |
|---|---|---|---|---|
| `OrderEventHub` 持久化订单快照 | 订单事件自身的稳定事件键；快照为持久化 JSON | 内存规范属性为 `ShopId`；历史 JSON 属性名仍为 `ShopKey`（显式 JsonProperty） | 运行时通过已验证 ShopId 解析店铺上下文；快照不把授权密钥作为身份 | 快照恢复时验证 ShopId 与当前店铺上下文一致；旧 JSON 不迁移、不改字段名；歧义事件 fail-closed。 |
| 自动发货订单事件游标 | 按店铺与 seller 分组的游标记录 | 内存规范属性为 `ShopId`；历史 JSON 字段 `ShopKey` 保持原样 | 通过规范 ShopId 解析运行时店铺 | 游标只在唯一 seller 归属和精确 ShopId 匹配时迁移；恢复失败暂停消费，避免跳过订单；不改变游标时间戳和历史文件格式。 |
| `SellerReceiptClaimStore` / `SellerReceiptClaim` | `ReceiptKey` SHA-256 BLOB 主键 | 不保存明文；哈希输入第一段为 ShopId，随后为 conversation key 与 canonical receipt ID | 物理发送尝试 ID 仅用于认领所有权，不是店铺主体 | 事务使用 `BEGIN IMMEDIATE`、WAL 与 `synchronous=FULL`；回执认领仅代表证据归属，不授予发送/发货权限；字段改名不改变哈希输入字节序，既有 SQLite 键兼容。 |

本批次 PR #776、#777、#778 已分别完成订单事件快照、自动发货游标和回执认领的 ShopId 语义规范化。历史 JSON `ShopKey` 和 SQLite 表结构均保留；本次不执行生产数据迁移。



## 2026-12-24 追加核实：Windows 本地 SQLite 业务状态表

以下表使用历史列名 `ShopKey`，其值均为非秘密 ShopId。它们不是服务端 ShopAccessKey，也不使用 RuntimePrincipalId 代替店铺分区键。

| 本地表 / 实体 | 主键 / 索引 | ShopId 范围 | 核验结果 |
|---|---|---|---|
| `VisualUnderstandingRuleEntity` | `EntityId` PK；`(ShopKey,Seller,Enabled,UpdatedAtTicks)` 索引 | 每次 Load/Save/Delete/TryMatch 均按 ShopId + Seller 查询；操作前解析精确 ShopId 并核对 Seller | 通过；不同店铺的 OCR 规则不共享。 |
| `BotDraftOwnershipRow` / `BotDraftRecoveryRow` | 确定性草稿所有权 ID；恢复行关联 OwnerId、Generation、内容哈希 | 所有权 ID 输入含 ShopId、Seller、Buyer 和输入身份；恢复行比较 ShopId/Seller/SellerRef/Buyer/Generation/内容哈希 | 通过；恢复前再次核对当前店铺，不能仅凭 Buyer 或窗口标题恢复。 |
| `SendDeliveryWatchdogPendingRow` | `Id` PK；ShopBuyer 与 ReplyTrace 索引 | 持久化 ShopId；未上传回执按 ShopId + Seller 读取及确认；待发送与物理尝试校验继续使用精确店铺上下文 | 通过；不能跨店上传回执或确认另一店铺的发送。 |
| `BuyerGenerationRecoveryRow` | 复合作用域哈希 ID | ID 输入为 ShopId + Seller + Buyer；恢复快照和会话 generation 继续比较 ShopId | 通过；重启恢复按店铺隔离。 |
| `VisualImageKnowledgeAutoImportJob` | `JobId` SHA-256 | JobId 由 ShopId + 原始消息身份生成；处理前核验当前 ShopId 和 Seller，图片缓存/知识写入继续带同一作用域 | 通过；任务租约不能把另一店铺的 OCR 图片知识写入当前店铺。 |
| `AiOptimizationRecordEntity` | `EntityId` PK；`(ShopKey,Seller,UpdatedAtTicks)` 索引 | 新记录写入规范 ShopId；读取按 ShopId + Seller 精确过滤 | 通过；旧空 ShopKey 记录仅在 `ResolveRuntimeBySellerNick` 能从在线 QN 与持久化 profile 唯一解析到同一 ShopId 时回填；多店昵称歧义会停止回填，不做猜测。 |

本轮只审阅本地 SQLite 的建表、复合索引、生成键、读取过滤和恢复校验。所有历史列名 `ShopKey` 保持不变；不重建表、不重算主键、不改写既有行。


## 2026-12-24 追加核实：RuntimePrincipalId 间接隔离与重绑定清理

下列服务端表没有独立 ShopId 列，使用 client_id（运行时主体 ID）作为主键或分区键。它们的店铺隔离依赖 bot_shop_authorizations.shop_identity_key UNIQUE 与 runtime_client_id UNIQUE 的一对一映射。只有显式、经用户确认的旧令牌重绑定流程，才允许把主体改用于另一店铺；该流程必须在同一数据库事务中清除旧主体数据。

| 表 / 表族 | 租户键 | 重绑定清理 | 约束 |
|---|---|---|---|
| bot_web_settings_ack / bot_web_auto_reply_rules | client_id | 在 TOKEN_SCOPED_STATE_TABLES 固定清理白名单中 | Web 设置回执、自动回复规则不能在主体改绑后暴露给另一店铺。 |
| bot_web_ai_model_settings / bot_store_rule_state | client_id | 固定清理白名单中 | AI 模型端点配置与店铺规则状态只属于当前 RuntimePrincipalId；不能因店铺昵称相同而复用。 |
| wecom_client_settings | client_id | 固定清理白名单中 | 企业微信配置按运行主体隔离；授权主体变更时清除旧店铺配置。 |
| bot_client_bot_enabled | client_id；历史 shop_key 字段也存 ShopId | 固定清理白名单中 | Bot 启用状态同时保留 ShopId 校验；不能只按全局开关推断授权。 |
| bot_client_data_backups | client_id | 固定清理白名单中 | 云备份元数据随运行主体清理；客户端加密备份本体仍有独立 ShopId/DPAPI 完整性检查。 |
| bot_messages / bot_commands / bot_client_state | client_id | 固定清理白名单中 | 消息、命令和客户端状态按运行主体隔离；命令出队仍需校验 ShopId 与设备注册身份。 |
| wecom_handoff_tickets / wecom_handoff_commands | 票据继承 client_id；命令通过 ticket 关联 | 专用清理逻辑先删子命令，再删票据 | 不直接携带 client_id 的子命令不能绕过父票据作用域；失败时整个重绑定事务回滚。 |
| bot_client_shop_binding_history | (client_id, shop_key)，shop_key 为 ShopId | 不作为普通状态表清除；保留显式解绑墓碑 | 历史记录阻止旧版运行请求静默重新绑定；不能把解绑历史当作待清理垃圾数据。 |

代码依据：TOKEN_SCOPED_STATE_TABLES 固定白名单、_delete_if_table_exists 的列检查和事务失败回滚，以及 _delete_old_shop_wecom_handoffs 的子命令先行清理。重绑定清理仅按明确的 client_id 执行，不会扫描并合并其它主体，也不会删除别的 ShopId 的数据。

本次仍只补充审计矩阵，不改变服务端表结构、索引或任何生产记录。
