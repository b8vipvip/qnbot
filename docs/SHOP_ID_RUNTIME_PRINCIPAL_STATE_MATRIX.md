# ShopId / RuntimePrincipalId 授权生命周期状态矩阵

> 审计批次：2026-12-26；基于 master `a89a66bb28c50ca34befeb87a46fc5c16d7ea5ed` 及本批次管理端 ShopId 规范化改动。
>
> 本文描述服务端授权注册表、运行时主体和本地店铺身份之间已由代码/回归测试验证的状态关系。它不是数据库迁移计划，不授权改写历史数据或放宽一店一主体约束。

## 身份与凭证

| 字段 | 语义 | 可否作为授权凭证 |
|---|---|---|
| `ShopId` / `shop_identity_key` | 店铺唯一、非秘密业务身份；旧字段是兼容别名 | 否 |
| `ShopAccessKey` | 服务端签发的高熵 bearer secret；仅以 hash 保存 | 是，仅作为 Authorization Bearer |
| `RuntimePrincipalId` / `runtime_client_id` | `client_tokens.id` 对应的内部运行时主体 | 否 |
| `OwnerClientId` / 父级 `client_id` | 授权管理关系中的 owner 主体 | 否 |
| `auth_version` | 使旧 Web 登录会话在密钥轮换/状态变更后失效的版本号 | 否 |

## 运行时认证方案标识

新响应提供 `auth_scheme`：`shop_access_key` 表示 Bearer ShopAccessKey，`shop_web_session` 表示已认证的管理端 Web 会话，`legacy_client_token` 表示仅限迁移窗口的旧令牌桥接。旧 `auth_mode` 字段及其历史值继续保留，供旧客户端兼容；新逻辑应读取 `auth_scheme`，不得从 `shop_key` 字段名推断凭证语义。

## 状态与允许的转换

| 状态 | 持久化事实 | 运行时结果 | 允许的下一步 |
|---|---|---|---|
| 本机仅有 ShopId，未登记 | 本地 profile 有 ShopId；服务端无授权映射 | 不代表已绑定；公开 runtime enrollment 不能自行认领身份 | 管理员核验 ShopId 后签发 |
| 已签发、启用 | 授权行把一个 ShopId 唯一映射到一个 RuntimePrincipalId；保存 ShopAccessKey hash 与非秘密 prefix | Bearer secret、ShopId header 和主体映射均匹配时允许访问 | 停用、轮换、撤销 |
| 已停用 | 授权行保留，`enabled=0` | 拒绝运行时访问 | 管理员重新启用或轮换/撤销 |
| 已轮换 | ShopId 与 RuntimePrincipalId 不变；新 secret hash/prefix 替换旧值，`auth_version` 递增 | 旧 ShopAccessKey 失效；旧 Web 会话因版本不匹配被拒绝 | 用新 secret 更新该店铺所有设备 |
| 已撤销（墓碑） | 保留 ShopId 与主体映射；密钥 hash 被替换、prefix 清空、`enabled=0`、`revoked_at` 写入、`auth_version` 递增 | 旧 secret 失效；空 key 墓碑不能被普通 toggle 重新启用 | 只能由管理员显式重新签发 |
| 迁移冲突隔离 | 冲突表保存一个 ShopId 的候选 RuntimePrincipalId 列表 | 不把候选当作已授权关系，不自动合并或选择 | 只读审计、人工核验后另行处理 |

## 关键不变量

1. 一个 ShopId 只能有一个有效授权映射，一个 RuntimePrincipalId 也只能映射到一个 ShopId；不要因为“多设备”而复制或合并主体。
2. 多台 Windows 设备可以使用同一店铺的 ShopAccessKey，但不同 ShopId 不能共用该密钥。
3. ShopAccessKey 轮换、停用、撤销和重新签发不得改变 ShopId；撤销不删除知识库、消息、订单、规则、备份等业务数据。
4. ShopId header 是请求方声明的租户身份，不是凭证。服务端必须同时验证 Bearer secret 与授权映射；身份不匹配时 fail-closed。
5. 旧客户端令牌桥接只服务于尚未迁移的既有绑定。一旦 ShopId 已进入授权注册表（包括停用/撤销墓碑），不得回退到旧令牌绕过授权。
6. 旧主体重绑定只允许在显式确认的迁移流程中执行；按固定 `TOKEN_SCOPED_STATE_TABLES` 白名单清理旧主体状态，并在同一事务中完成。解绑历史作为墓碑保留，不能作为普通缓存删除。
7. 授权冲突审计必须有界、只读；不能在审计请求中写入、重绑定、删除或合并任何主体数据。
8. 管理端新请求使用 `shop_id`；`shop_identity_key` 仅为兼容输入/响应别名。一次性响应中的 `shop_key` 仍是 ShopAccessKey 旧别名，不能误读为 ShopId。

## 代码与回归依据

- `services/api-control-plane/bot_shop_authorization.py`：签发、验证、停用、轮换、撤销、墓碑与只读身份审计。
- `services/api-control-plane/app.py`：旧令牌桥接边界与 RuntimePrincipalId 解析。
- `services/api-control-plane/bot_web_console.py`：Web 登录会话绑定 `auth_version`。
- `services/api-control-plane/tests/test_bot_shop_authorization.py`：一店一主体唯一性、跨店密钥拒绝、旧令牌桥接、撤销墓碑、显式重新签发、冲突隔离、ShopId 新旧参数兼容。
- `tests/test_shop_authorization_enrollment_security.py`：公开 enrollment 禁止自助认领、管理员签发边界、轮换后 Web 会话失效、只读审计守卫。
- `docs/SHOP_ID_DATABASE_SCOPE_MATRIX.md`：按表记录显式 ShopId 分区与 RuntimePrincipalId 间接隔离关系。

## 本批次边界

- 不重命名 SQLite 历史列（包括 `shop_key`、`shop_key_hash`、`client_id`）。
- 不改写历史授权行、ShopId、RuntimePrincipalId 或业务数据。
- 不改变 `X-Shop-Key` 兼容协议；新客户端和管理端优先使用规范 ShopId 名称。
- Windows 双店铺/多设备真实千牛验收仍需正式版发布后完成，并将证据回填主线 Issue #719。
