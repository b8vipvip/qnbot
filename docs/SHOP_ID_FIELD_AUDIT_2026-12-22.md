# Qnabot 店铺身份与授权字段审计（2026-12-22）

## 结论

本项目必须严格区分三种不同的数据：

1. **ShopId**：店铺唯一业务身份，稳定且非秘密。
2. **ShopAccessKey**：服务端签发的高熵授权凭证，仅用于 Bearer 认证，属于秘密。
3. **RuntimePrincipalId**：数据库内部运行数据主体 ID / 外键，不是店铺身份，也不是授权凭证。

任何 UI、API、日志或数据迁移都不得把这三者互相替代。

## 当前字段映射

| 位置 | 当前字段 | 实际含义 | 处理规则 |
|---|---|---|---|
| Windows `ShopContext` | `ShopId` | 规范店铺身份 | 新代码首选 |
| Windows `ShopContext` | `ShopKey` | `ShopId` 的兼容属性别名 | 仅为旧调用保留，不是密钥 |
| Windows profile JSON | `shop_id` | 规范店铺身份 | 新版本写入 |
| Windows profile JSON | `shop_key` | 同一 ShopId 的旧 JSON 字段 | 继续读写，保障旧版本兼容 |
| Control Plane 授权表 | `shop_identity_key` | ShopId | 现有数据库规范身份列，暂不重命名 |
| Control Plane 授权表 | `shop_key_hash` | ShopAccessKey 的 SHA-256 摘要 | 历史列名；绝不能存 ShopId 明文 |
| Control Plane 授权表 | `key_prefix` | ShopAccessKey 的非完整前缀 | 仅用于后台展示 |
| 管理员签发/轮换 API | `shop_access_key` | ShopAccessKey 明文，一次性返回 | 新客户端/后台优先使用 |
| 管理员签发/轮换 API | `shop_key` | 同一个 ShopAccessKey 的旧响应别名 | 兼容旧后台；不得解释为 ShopId |
| Runtime 请求头 | `Authorization: Bearer` | ShopAccessKey | 认证凭证 |
| Runtime 请求头 | `X-Shop-Key` | ShopId | 历史 Header 名；绝不是密钥 |
| 旧绑定表 | `bot_client_shop_binding.shop_key` | ShopId | 历史列名，迁移前只按身份处理 |
| 旧业务表 | `client_id` / `runtime_client_id` | RuntimePrincipalId / 外键 | 不得独立证明店铺所有权 |
| 运行时诊断 | `claimed_shop_id` | 请求者声明的 ShopId（不可信 Header） | 新字段 |
| 运行时诊断 | `claimed_shop_key` | 同一值的旧诊断字段 | 兼容别名 |

## 本轮已实施

- `ShopProfile` 使用 `ShopId` 作为规范属性。
- 本地 profile / registry JSON 新增 `shop_id`；旧 `shop_key` 继续双写，值始终相同。
- 旧 JSON 仅含 `shop_key` 时仍可读取；显式 `shop_id` 不会被旧别名覆盖。
- 注册表碰撞检查、排序、完整性验证、克隆和 ShopContext 构造统一使用 `ShopId`。
- 管理员签发和轮换响应新增 `shop_access_key`，旧 `shop_key` 保留为同值兼容字段。
- 运行时 401 诊断新增 `claimed_shop_id`，旧 `claimed_shop_key` 保留为同值兼容字段。
- 新增静态回归测试。
- 不修改现有 ShopId、不重签授权、不改数据库列、不改请求 Header、不迁移任何业务数据。

## 必须保留的授权边界

- 只有有效 ShopAccessKey 的 Bearer 验证成功，才代表服务端授权有效。
- X-Shop-Key 只用于把已认证请求绑定到当前 ShopId；单独提供它不能获得访问权限。
- ShopAccessKey 必须映射到唯一 ShopId 和唯一 RuntimePrincipalId。
- 一个 ShopId 至多有一个有效授权关系；轮换密钥不得改变 ShopId。
- 同店多设备可以使用同一个 ShopAccessKey；单设备多店必须分别保存每个店铺的凭证。
- 已迁移或已撤销的 ShopId 不允许通过旧 client token 回退访问。
- 清除本机 DPAPI 凭证不撤销服务端授权；停用/轮换授权不删除知识库、消息、订单、规则、备份或 RuntimePrincipalId。
- 昵称、卖家展示名、窗口标题和 CDP SessionId 均不能作为自动合并身份的证据。

## 授权删除与旧令牌回退保护

删除 ShopAccessKey 不能物理删除 `bot_shop_authorizations` 中的身份授权行。否则同一 ShopId 的历史旧 client token 可能因授权记录消失而重新通过 `sync_legacy_binding` 的兼容分支。

当前修复采用软撤销：
- 将原授权行置为 `enabled=0`，清空 `key_prefix`，更新为不可用的随机凭证摘要。
- 设置 `revoked_at` 并递增 `auth_version`，保留 ShopId 与 RuntimePrincipalId 作为撤销墓碑。
- 旧 ShopAccessKey 不再解析；旧 client token 也因授权行仍存在而不能回退。
- 重新签发时在原行更新密钥，保留同一 ShopId 与 RuntimePrincipalId，不新建第二个主体。
- 知识库、消息、订单、规则、设备及历史数据均不删除。

## Windows DPAPI 凭证文件

`control-plane-token.json` 保存的是服务端 ShopAccessKey 的 DPAPI 密文，而不是 ShopId 本身：
- `protected_token`：DPAPI CurrentUser 保护后的 ShopAccessKey 密文。
- `fingerprint`：ShopAccessKey 的短 SHA-256 指纹，用于诊断，不可用于认证。
- `shop_id`：规范身份元数据，决定本机凭证槽位和 DPAPI entropy。
- `shop_key`：旧版 JSON 身份元数据兼容别名，与 `shop_id` 同值，不是授权密钥。
- DPAPI entropy 仍使用原始 ShopId 字节值；把代码属性从旧别名改为 `ShopId` 不改变 entropy，因此不会使既有凭证无法解密。
- 新版本双写 `shop_id` 与 `shop_key`；旧文件只有 `shop_key` 时仍可读取。

## 后续分阶段工作

### P0：运行时入口与兼容路径
- 对全部 FastAPI runtime routes、Web Console、流式请求、AI 代理、知识库、企业微信和诊断中间件建立入口矩阵。
- 对 Bearer ShopAccessKey、旧 client token、X-Shop-Key ShopId 三者组合做成功/拒绝测试。
- 验证已迁移、已停用、已轮换、身份不匹配时全部 fail-closed。
- 旧 client token 兼容仅允许迁移前已存在的绑定；明确最终关闭版本与观测指标。

### P1：数据分区
- 盘点所有 `client_id`、`runtime_client_id`、`shop_key`、`shop_id` 组合索引和外键。
- 明确每张表的主分区键究竟是 ShopId 还是 RuntimePrincipalId。
- 对缺少 ShopId 的旧行隔离，不得按当前 token、店铺昵称或最近登录店铺补挂。
- 后续迁移需先只读盘点，再以版本门控双读/双写、行数与 SHA-256 校验、回滚日志完成迁移。
- 在完整迁移和备份验证前，不删除旧列、不改变外键、不重建 RuntimePrincipalId。

### P1：客户端与后台命名
- 分批把新 C# 变量、方法、DTO、日志参数中的 ShopKey 改为 ShopId；旧 public 属性保留兼容。
- 管理后台逐步优先读取 `shop_access_key`，旧 `shop_key` 响应只在兼容窗口内保留。
- 后续引入版本化 `X-Shop-Id` Header；新旧 Header 同时出现时必须相等，否则拒绝。未完成全量客户端升级前不得移除 `X-Shop-Key`。

### P0：实机验收
- 两个不同店铺（包括同名昵称）在同一 Windows 设备上并行运行，数据和授权严格隔离。
- 同一店铺在两台设备上使用同一 ShopAccessKey。
- 未授权本地 ShopId、错误密钥、跨店密钥、停用密钥、轮换后的旧密钥均被拒绝。
- 旧 profile JSON 升级后保持 ShopId、目录、DPAPI 凭证、知识库、规则、订单和消息不变。
- 新版本双字段 JSON 可被旧版客户端安全读取。

## 明确禁止

- 禁止把 `qn_...` 本地 ShopId 当作服务端密钥。
- 禁止把 `qns_...` ShopAccessKey 当作店铺目录名、知识库 Tenant 或业务分区键。
- 禁止把 `runtime_client_id` 展示给用户或当作第二个店铺身份。
- 禁止按昵称自动合并店铺或自动迁移数据。
- 禁止直接全仓库文本替换 `shop_key`。
- 禁止在未完成数据盘点、校验和回滚方案前删除旧数据库列。


## 2026-12-23 增量审计：管理后台和服务端凭据变量

本次复核确认此前“字段映射表”正确区分了两种相反语义的旧字段，但管理后台展示仍有命名偏差：
- 管理后台授权列表把 `shop_identity_key` 显示为“内部身份 ID”，现已改为“店铺身份 ID（ShopId）”。
- 消息追踪和 AI 请求筛选框的 `shop_key` 查询参数实际接收 ShopId，界面已改标为 ShopId；查询参数保留以兼容历史 API。
- 授权列表、签发/轮换弹窗原先称服务端秘密为 ShopKey；现改为 ShopAccessKey，并优先读取新响应字段 `shop_access_key`，仅在缺失时回退旧响应别名 `shop_key`。
- “删除授权码”实际调用软撤销/凭证墓碑逻辑，不删除店铺授权行和数据；界面改为“撤销授权”，避免误导操作语义。
- Python 授权模块中高熵凭据的本地变量和摘要 helper 已统一为 `shop_access_key` / `_shop_access_key_hash`。数据库历史列 `shop_key_hash` 保留，不做危险 schema 改名。
- Web Console 登录路径的输入凭据变量改为 `shop_access_key`；旧 Web 登录请求字段保持兼容。

### 本轮未做的迁移

- 未删除或重命名数据库 `shop_key`、`shop_key_hash`、`shop_identity_key` 等历史列。
- 未改变 `X-Shop-Key`、查询参数 `shop_key`、旧 JSON `shop_key` 和响应 `shop_key` 的兼容含义。
- 未改变 RuntimePrincipalId / `runtime_client_id` 的数据库关联与管理 API 路径。
- 未重签、轮换、撤销任何生产授权，也未迁移或合并任何店铺数据。

### 2026-12-27 第三批：Web Console Sync 内部身份字段规范化

BotWebConsoleSyncService 使用的 in-memory ShopWebState、消息签名索引、QN 查找映射与本地哈希输入均已统一读取 `ShopContext.ShopId`；`shop_key` JSON/HTTP 字段仍作为显式兼容别名发送 canonical ShopId。该变化不改变消息键哈希的 ShopId 字节输入、SQLite schema、服务端协议或旧客户端兼容。

### 后续审计队列

1. 逐条检查 Python runtime route、Web Console、AI/消息/知识库 API 中的局部变量与 Pydantic 字段：区分 ShopId 参数、ShopAccessKey 凭据、RuntimePrincipalId 外键。
2. 盘点 C# 业务方法和日志中仍使用 `ShopKey/shopKey` 的身份变量，分批改为 ShopId；保留旧 public 属性和 wire/JSON 名称兼容。
3. 检查所有 API 响应、诊断和日志是否泄漏 RuntimePrincipalId 或 ShopAccessKey 明文。
4. 对数据库各表逐项标注 tenant key、runtime principal FK、ShopAccessKey hash，确认不存在跨店分区混用。
5. 完成全量 Python、Windows Static Gate、Windows x64 构建和真实双店铺验收后，再更新 Issue 完成状态。

- 条件性业务建议 runtime routes 之前仍直接依赖 `X-Shop-Key` FastAPI 参数并比较 `client.shop_key`，会拒绝仅携带规范 `X-Shop-Id` 的客户端。现已统一调用 `request_shop_id(request)` 并与 `client.shop_id` 比较；保留旧参数仅为请求兼容，增加 canonical-only 和双头冲突回归。
- AI proxy 路径参数与消息追踪写入逻辑之前把 ShopId 命名为 `shop_key` 并比较兼容别名。现改为 ShopId 本地变量/路径参数和 `client.shop_id`，响应保留旧 `shop_key` 别名；消息追踪的历史 SQLite 列名仍保留。
- Bot 总开关同步现以 `shop_id` 本地变量校验和返回规范身份，同时保留数据库 `shop_key` 列及响应兼容别名。
- Runtime auth failure diagnostics 内部将请求头身份变量改为 `claimed_shop_id`，对外 `claimed_shop_key` 保留为旧字段别名。

- Windows 店铺设置的本机身份摘要、首次登记提示和授权管理窗口统一显示 ShopId / ShopAccessKey；不再把本机 ShopId 标成“内部身份 ID”或把 DPAPI 中的秘密凭证称为 ShopKey。
- `ShopContext` 构造参数已改名为 `shopId`；`ShopContextLocator` 增加 `ResolveRuntimeByShopId` / `FindConnectedQnByShopId`，原 ShopKey 方法保留为显式兼容转发；活动会话增加 `GetActiveShopId`，旧 getter 仅作别名。设置窗口、右侧面板和控制面板状态入口切换到规范 API。
- 店铺授权状态 DTO 增加规范 `ShopId`，旧 `ShopKey` 是同值别名；新增 `GetBoundShopIdsAsync`，旧 `GetBoundShopKeysAsync` 仅作兼容转发。
- 发现客户端授权状态分类器仍匹配旧服务端错误文案（ShopKey），但服务端已返回 ShopAccessKey / ShopId。现同时识别新旧错误文案，避免无效凭据或身份不匹配被误报为通用连接失败。
- AI model settings sync 与店铺规则 sync 此前仅用 FastAPI 的 `X-Shop-Key` 参数校验绑定；虽然运行时认证中间件支持 `X-Shop-Id`，但这两个路由会在业务层再次拒绝 canonical-only 请求。现均使用共享 `request_shop_id(request)`，与 runtime principal 绑定的 ShopId 比较；保留旧 Header 参数仅用于直接调用/滚动兼容，并新增 canonical-only 与双头冲突回归测试。
- 本机店铺设置 JSON 原先只写历史 `shop_key` 字段。现新增规范 `shop_id` 并与旧 `shop_key` 双写；旧文件仅有 `shop_key` 时反序列化自动填充 ShopId。DPAPI entropy 字符串及实际 ShopId 字节值完全不变，现有加密文件不会因字段升级失效。
- 店铺目录路径验证与 scoped settings lock 已使用 ShopId 命名；路径字符串、目录位置、锁键值及原有隔离边界不变。
- 额外确认图片知识同步请求体的 `shop_key` 当前表示 ShopId（不是 ShopAccessKey），但新客户端请求体尚未统一双写 `shop_id`；服务端数据库历史 `shop_key` 列同样是 ShopId。该请求体字段迁移列为后续独立批次，需加双字段冲突校验和旧客户端兼容，不能直接重命名数据库列。
- 明确记录一个历史例外：仅 admin create/rotate 授权响应中的 `shop_key` 是 ShopAccessKey 的一次性旧别名；同名的 runtime/business API `shop_key` 则是 ShopId。所有新客户端必须使用上下文明确的 `shop_access_key` 或 `shop_id`，不得只按字段名推断。

## 2026-12-23 第二批：ShopId 兼容边界、图片分块请求体与运行时回归

- Windows 本地 profile.json、shops.json、DPAPI token 文件和 scoped settings 文件的 JSON 反序列化不再让 C# 兼容属性 ShopKey 直接占用旧 shop_key JSON 名称；旧 JSON 字段由显式 LegacyShopKey 接收。新字段 shop_id 与旧字段同时存在时必须相等，冲突则拒绝加载；旧文件仅有 shop_key 时仍能恢复。新写入双写两个 JSON 字段。
- 保留 Bot.ShopScope.ShopKeyLockRegistry 运行时类型全名。该类型名虽含历史 ShopKey，但属于已有 PowerShell/反射验收脚本和可能的外部诊断依赖；其锁键实际传入 ShopId。不能为追求命名一致而破坏反射兼容。
- 知识 V2 修订操作锁使用 canonical ShopId 作为锁键，原 ShopKeyLockRegistry 类型名不变。
- Windows 业务会话、买家去重、消息安全、接待工作流、学习和知识同步等部分新改代码改用 ShopId 局部变量/API；旧 ShopKey 属性、方法、wire 名称和数据库列保留为明确兼容层。禁止批量文本替换所有旧名字。
- 图片知识分块上传会话创建请求现接受规范 shop_id，继续接受旧 shop_key；两个字段同时提供时必须一致，否则拒绝。Windows 客户端同时发送两字段，服务端内部使用 data.shop_id，上传会话历史 SQLite 列仍保留 shop_key。新增模型级测试覆盖规范字段、旧字段、冲突和缺失身份四种情况。
- 修正 Control Plane、Web Console、Windows 店铺绑定设置、Bot 连接设置、备份提示和后台部署说明中仍把 ShopAccessKey 称为 ShopKey、或把 ShopId 称为内部身份 ID 的可见文案。管理员授权响应仍仅保留 shop_key 作为一次性密钥旧别名。
- Windows x64 构建曾暴露 ShopKeyLockRegistry 反射类型兼容回归，已恢复原类型名并保留 ShopId 锁键；对应 Actions 正在重新验证。
- API Fast Gate 在一次中间提交通过（2934 passed / 82 skipped），随后对 Desk 身份日志统一改名时发现 2 个静态断言仍使用旧文案，已同步更新为 ShopId；最终 head 的 API Full Gate 与 Windows x64 构建仍需完成。

### 仍待完成的真实数据面审计

1. 普通图片知识同步主请求体、对话知识 API 的 shop_key 字段尚未全部升级为 shop_id 双字段协议；分块上传会话创建接口已完成第一步。需要逐路由迁移并拒绝冲突，不改现有 SQLite 列。
2. bot_client_shop_binding、Knowledge V2、消息追踪、Bot 开关、AI 设置、规则同步、订单、交接、图片上传等数据库表仍有历史 client_id / runtime_client_id / shop_key 字段。必须逐表输出主键、tenant key、RuntimePrincipalId 外键、ShopAccessKey hash 的矩阵，当前只确认部分表，不得宣称数据库全量迁移完成。
3. Python 业务模块内部仍有大量 shop_key 参数/局部变量实际表示 ShopId；要按边界逐模块改名并保留 SQL/JSON 兼容，不能全仓库替换。
4. C# 仍存在旧 ShopKey 属性/参数调用；新改动逐步使用 ShopId API，但需继续审计跨项目公开 DTO、日志、配置、反射和脚本依赖。
5. 完成当前 PR CI、合并前全量静态/运行时回归，再进行真实双店铺、多设备与撤销/轮换验收。没有真实设备证据前不得勾选实机验收。
## 2026-12-24 — Bot Web conversation sync payload

The `/api/runtime/v1/bot-web/sync` request body previously required the legacy `shop_key` property even though the Windows client already sent both `shop_id` and `shop_key`. The model now validates both aliases, rejects missing/conflicting identities and normalizes both to one ShopId. Route-level scope validation, device registration, tenant lookup and command polling use canonical `data.shop_id`. Historical database columns and message/device keys remain unchanged; no authorization or data migration is performed.


## 2026-12-24 — Store Rule Cloud Sync canonical ShopId call-site

`StoreRuleCloudSyncService` now uses `ShopContext.ShopId` for its per-shop in-process synchronization state key, diagnostics, and request identity headers. It continues sending both `X-Shop-Id` and the legacy `X-Shop-Key` header with the exact same non-secret ShopId value during the compatibility window. The Bearer ShopAccessKey remains sourced only from the per-shop credential store and is passed only to Authorization by `ShopRuntimeCredentialAuthority`.

The historical persistent parameter scope/key names (`shop-cloud`, `StoreRuleCloudRevision`, `StoreRuleCloudLastHash`) and shop-scoped backup paths are unchanged. This is a source-semantic cleanup only: no local profile, revision, hash, backup, authorization credential, or server state is rewritten.


## 2026-12-24 — Image knowledge route canonical field consumption

The image-knowledge save, legacy-migration, and bidirectional sync route implementations now consume normalized `data.shop_id` from the shared canonical request model. The model still accepts legacy `shop_key`, validates matching dual-field payloads and rejects missing/conflicting identity before route execution. The runtime sync header comparison also uses a canonical `header_shop_id` local variable.

Existing SQL `shop_key` columns and query predicates are unchanged; response objects expose canonical `shop_id` alongside `shop_key` as a compatibility alias with the same ShopId value. This does not change authorization credentials, image IDs, revisions, SHA-256 deduplication, tombstones, or cursor semantics.


## 2026-12-24 — Bot Enabled runtime poller

The Windows Bot Enabled poller now partitions its retry/backoff dictionary, in-flight synchronization set, active-shop snapshot and diagnostics by `ShopContext.ShopId`. It sends both `X-Shop-Id` and legacy `X-Shop-Key` with the same non-secret ShopId. Conflict-detail parsing prefers `bound_shop_id` and falls back to the legacy `bound_shop_key` field. The per-shop ShopAccessKey remains sourced by `ShopRuntimeCredentialAuthority` and sent only in Authorization.

The server-side `bot_client_bot_enabled.shop_key` column and response compatibility fields are unchanged. No retry timing, desired/current state transition, local settings scope, authorization credential or persisted row is modified.


## 2026-12-24 — Bot Web command claim helper

The private `_command_rows` helper names its tenant argument and authorization-binding local as `shop_id` / `bound_shop_id`. The queued Knowledge V2 command JSON continues to read the historical `shop_key` property as a compatibility wire field, and the helper verifies that value equals the canonical ShopId argument before claiming. The runtime principal binding is checked again before atomic claim.

No `bot_commands` schema, payload format, claim token, device association, command state transition, or historical command row is changed.


## 2026-12-24 — Shop Reception Config canonical identity

`ShopReceptionConfigService` validates and invalidates its per-shop cache using `ShopContext.ShopId`, and comments, validation errors, default profile notes and migration notes call the tenant identifier ShopId. The profile still resolves the exact `ShopContext` and enters the existing `ShopSettingsScope`; the path remains `shop-reception-rules.json` under the same shop-scoped directory. Legacy file path fallback, schema versions, JSON fields, backups, fingerprints and manual-review/automatic-recharge safety invariants are unchanged.

No currently-v3 reception profile, backup, file path, rule, or authorization credential is rewritten by this semantic cleanup. The pre-existing V1/V2 migration remains active and unchanged in behavior; if invoked, it produces the same v3 profile with ShopId terminology in its migration note.


## 2026-12-24 — Knowledge Center V2 UI scope

Knowledge Center V2 quality, revision, conflict/operations, records, sandbox and nested reconciliation views now store their resolved tenant identity in private `_shopId` fields and resolve the exact shop with `ResolveRuntimeByShopId`. The shared UI context helper exposes `ResolveShopId`; the old `ResolveShopKey` helper remains a source-compatibility wrapper. UI-facing validation messages now call the identifier ShopId.

This is a terminology/API migration only. It does not rename serialized knowledge-package fields such as `SourceShopKey` or `ShopKey`, change any JSON property names, database columns, file paths, tenant keys, authorization credentials, or existing scope checks. The `RequestedShopKey` window property remains a compatibility input until a separately audited caller migration.


## 2026-12-24 — Native Desk binding registry and RPA

The native Desk registry now uses `ShopIdToHwnd` / `ActiveShopIdByHwnd`, `ResolveUniqueShopId`, and ShopId-named APIs for exact Desk lookup, active-session validation, seller binding and recovery. The multi-shop RPA keeps its cached binding identity in `_sellerDeskBoundShopId`, resolves `ShopContext.ShopId`, and calls the canonical registry APIs. The runtime session coordinator's explicit shop-binding entry point resolves the QN by `ShopContext.ShopId`.

Historical registry method names (`FindSellerDesk`, `GetShopKey`, `ResolveMappedShopKeyForReadOnlyUi`, `IsSellerForDesk`, and `BindResolvedSeller`) remain explicit source-compatibility wrappers whose values are ShopId. No persisted schema, HWND ownership rule, foreground/focus proof, CDP authority, retry behavior or fail-closed safety check is weakened.


## 2026-12-24 — Knowledge Center V2 shell follow-up

The remaining Knowledge Center V2 shell and overview internals now hold and resolve tenant scope as ShopId (`_shopId`, `ResolveShopId`, `ResolveRuntimeByShopId`, `GetActiveShopId`, and `FindConnectedQnByShopId`). Shop ownership comparisons and user-facing scope labels use ShopId. The old `RequestedShopKey` window input, public `ResolveShopKey`, and `RequireExactShop` helper remain explicit compatibility surfaces that forward the same non-secret ShopId; no persisted keys, paths, or tenant records are renamed.


## 2026-12-24 — Knowledge Center history scan window

The standalone/legacy Chat History scan window now stores its private scope as `_shopId`, resolves it through `ResolveShopId` and `ResolveRuntimeByShopId`, and verifies `ShopContext.ShopId` before any Knowledge V2 history write. No import payload, historical ShopKey field, database key, or learning policy is changed.


## 2026-12-24 — Knowledge Center window entrypoints

The Knowledge Center window now exposes `RequestedShopId`, `ShowForSellerByShopId`, and `ShowManagerAndLocateByShopId` as canonical entrypoints. The old `RequestedShopKey` property and method names forward the same non-secret ShopId for compatibility. Window scope resolution and AI optimization history reads now use `ResolveShopId` / `ResolveRuntimeByShopId`; user-facing scope labels identify ShopId. Historical AI optimization entity fields and SQL columns named `ShopKey` remain unchanged as persisted compatibility schema.


## 2026-12-24 — Vision reply task scope

The internal `VisionReplyTask` now exposes canonical `ShopId` as its stored scope property. Vision request, OCR-first knowledge lookup, timeline context, and reception evidence consumers read `task.ShopId`. The legacy in-process `ShopKey` property remains an explicit forwarding alias; the incoming burst's historical `ShopKey` value is copied only at the boundary and continues to represent ShopId. No persisted task schema, image cache key, authorization credential, buyer/session ownership rule, or cross-shop gate is changed.


## 2026-12-26 — Image knowledge, visual learning, V2 runtime and vision scope

- `VisualImageKnowledgeService` now reads `ShopContext.ShopId` for tenant-scoped repository access, sync state, image cleanup, diagnostics, and cross-shop conflict checks. Its historical entity/SQLite `ShopKey` and cloud `shop_key` fields continue to store the same ShopId value; no schema or wire-format migration is included. See PR #810.
- `VisualKnowledgeLearningService` now resolves persisted shop profiles through `ResolveRuntimeByShopId` and verifies the resolved `ShopContext.ShopId` before entering scoped operations. Existing observation/attachment SQL fields and public compatibility parameters remain unchanged. See PR #811.
- Knowledge V2 runtime warm-up/current-decision checks and Vision request sandbox/final-send checks now use `ResolveRuntimeByShopId` / `ShopContext.ShopId`. Buyer burst and method compatibility inputs remain unchanged and carry ShopId. See PR #812.
- `VisionMessageDecision` and `VisionWithdrawalAwarePipeline` now use the canonical ShopId resolver/property at their runtime boundaries. Cache/message compatibility keys and send gates are unchanged. See PR #813.
- These changes are source-semantic migrations only. They do not rename historical SQL columns, serialized entity properties, event DTO fields, attachment paths, cache keys, or public `shopKey` parameters. No stored records or production data are rewritten.


## 2026-12-29 runtime verification hardening

- A Windows-side ShopAccessKey verification is not considered successful solely because the endpoint returns HTTP 200. The response must include the exact canonical `shop_id`, or the documented legacy `shop_key` alias, and it must match the local profile's ShopId before authorization status is marked successful.
- Message-mirror history refreshes are pinned to the original authoritative CDP client/session across asynchronous identity reads. If the physical session is replaced or loses read-only UI authority before dispatch, the stale history request is cancelled.
- CDP serial-gate timeout logs include bounded wait duration and redacted shop/session references, without exposing credentials or raw identities.
- Under sustained elevated/critical system memory pressure, only the reconstructible Knowledge V2 cloud-sync baseline cache is eligible for staged LRU shedding (elevated: 8 states / 25k records / 16 MiB; critical: 4 states / 10k records / 8 MiB). Durable baseline/revision data remains on disk; active sync leases defer eviction until idle. Conversation timelines, durable messages/checkpoints, active sends and shop identity state are excluded.
- CI and static regression coverage do not replace real Windows, server-credential, live Qianniu, or 4GB sustained-load acceptance.
