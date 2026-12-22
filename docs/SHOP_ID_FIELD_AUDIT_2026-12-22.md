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
