# ShopId 数据库租户与 RuntimePrincipalId 字段矩阵

> 审计批次：2026-12-23（基于 main 提交 31da4da）
>
> 本文只记录已从当前建表/迁移代码核实的语义，不把历史列名当作规范命名。未列入的表仍需继续盘点。此文不是数据库迁移方案，不授权直接改列名或改写线上数据。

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
5. 图片知识数据、同步状态、墓碑和分块上传会话使用显式 `(client_id, shop_key)` 复合范围。常规图片知识同步请求体仍需逐路由完成 `shop_id` 双字段协议迁移；已完成的只是分块上传会话创建端点。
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

这三组表补入后，人工交接、消息回显和云备份已完成核心入口的 schema 核实；订单、店铺画像、其它插件模块仍需逐表加入。