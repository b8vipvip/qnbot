# ShopAccessKey 店铺授权升级（V2）

## 目标

废弃“一个客户端令牌绑定多个店铺”的授权模型。新模型以服务端签发的高强度 ShopAccessKey（服务端授权密钥）作为唯一店铺授权凭证：
- 一个服务端 ShopAccessKey 只对应一个店铺。
- 一个店铺可以在多台 Windows 设备使用同一个 ShopAccessKey。
- 一台 Windows 设备可以配置多个店铺，每个店铺分别保存自己的 ShopAccessKey。
- 客户端不再需要全局客户端令牌。
- 服务端可独立停用、恢复或重新签发每个店铺的 ShopAccessKey。

## 身份分层

旧版 ShopKeyGenerator 生成的短标识是确定性内部身份 ID，不是密码。V2 不把它升级为认证密钥，以免可预测标识被伪装为凭证。

| 字段 | 用途 | 是否秘密 |
|---|---|---|
| shop_identity_key / 旧 ShopKey（即 ShopId） | 本地目录、历史数据、知识库 Tenant 和业务数据隔离 | 否 |
| 服务端签发的 ShopAccessKey | API Bearer 认证；每个店铺独立 | 是 |
| runtime_client_id | 兼容既有数据库外键和数据分区 | 否，仅内部使用 |
| 旧客户端令牌 | 滚动升级期间兼容旧安装 | 是，迁移完成后停用 |

服务端只保存新 ShopAccessKey 的 SHA-256 摘要和前缀，不保存明文。明文只在签发时显示一次。

## 请求认证

新客户端请求同时携带：
- Authorization: Bearer <服务端签发的 ShopAccessKey>
- X-Shop-Key: <旧内部店铺身份 ID>

服务端先验证 Bearer ShopAccessKey，再确认它映射的 shop_identity_key 与 X-Shop-Key 完全一致，随后将对应 runtime_client_id 作为数据主体。内部身份 ID 单独出现时不能获得访问权限。

旧客户端可在迁移窗口内通过旧客户端令牌和迁移前既有绑定只读兼容；启用 V2 授权注册表后，旧令牌不能创建/认领新绑定、解除绑定、覆盖、重新启用或替代已停用的 ShopAccessKey。

## 服务端数据表

- bot_shop_authorizations：ShopAccessKey 摘要、内部店铺身份、运行主体、授权状态。
- bot_shop_authorization_candidates：已发现或待管理员审批的内部店铺身份。
- bot_shop_authorization_migration_conflicts：历史身份存在多个运行主体时的隔离记录。

历史 client_tokens 保留为内部数据主体和旧客户端兼容表，不删除。知识库设备外键、店铺配置、消息、订单和历史记录继续使用既有 runtime_client_id / 内部店铺身份，不执行数据合并或目录重命名。

## 首次授权流程

1. Windows 客户端在店铺设置中点击“配置本店 ShopAccessKey”。
2. 管理员先在服务端“店铺授权”页面登记店铺名称和可信内部店铺身份，并签发 ShopAccessKey；公开运行时接口不接受客户端自助认领身份。
3. 管理员复制一次性显示的 ShopAccessKey，安全交付给对应店铺设备。
4. 客户端用 ShopAccessKey + ShopId 调用验证接口；成功后使用 DPAPI CurrentUser 按店铺独立保存。
5. 同一店铺其他设备由管理员安全交付同一个 ShopAccessKey 后，重复执行绑定步骤。

## 撤销和恢复

- 停用 ShopAccessKey：立即拒绝该店铺后续请求，不删除数据。
- 恢复 ShopAccessKey：恢复同一授权记录，不创建新的 Tenant。
- 清除本机 ShopAccessKey：只清除本机 DPAPI 凭证，不影响其他设备和服务端授权。
- 重新签发 ShopAccessKey：新密钥替换旧摘要并递增授权版本；旧密钥和既有 Web 会话立即失效，所有设备需要更新本地凭证并重新登录。
- 禁止删除旧 client_tokens 数据主体，以免级联删除知识库设备和历史记录。

## 迁移策略

- 可唯一确定 runtime_client_id 的旧绑定自动进入候选列表。
- 一个内部身份对应多个运行主体，或多个内部身份共享一个运行主体时，记录冲突并隔离，不自动猜测归属。
- 旧客户端令牌只作为迁移前已存在绑定的只读兼容路径；V2 注册表启用后，旧令牌不能通过 claim/unbind 接口创建、认领或解除店铺绑定。
- 公开 runtime shop-auth/register 接口始终 fail-closed（403）；首次身份登记和 ShopAccessKey 签发仅允许管理员可信后台操作。
- 管理员为每个候选店铺签发新的 ShopAccessKey 后，Windows 和 Web 端逐店迁移。
- 所有业务入口（普通 API、流式请求、Web Console、企业微信、AI 代理、知识库、充值辅助）必须走统一认证解析。

## 验收清单

- [ ] ShopAccessKey 不能访问另一个内部店铺身份。
- [ ] 一个 ShopAccessKey 只能对应一个内部店铺和一个运行数据主体。
- [ ] 同一店铺两台或多台电脑可以同时使用。
- [ ] 一台电脑的多个店铺凭证互不覆盖。
- [ ] 禁用一个店铺不影响其他店铺。
- [ ] 清除本机凭证不删除服务端数据。
- [ ] 知识库、配置、订单、消息、规则、备份和设备记录完整保留。
- [ ] 普通、流式、Responses/Chat、企业微信和 Web Console 认证一致。
- [ ] 旧客户端令牌兼容路径在迁移完成后单独关闭。
- [ ] Python 测试、Windows x64 构建、安装升级测试和生产镜像检查全部通过。

## 当前实施状态

该文档对应 feature/shopkey-only-authorization 分支及 PR #674。服务端完整 CI 与 Windows 构建已在提交 `eed9deda` 通过；后续新增旧客户端绑定接口只读化及回归测试后，必须以最新 SHA 重新跑全量 CI。PR 仍需完成所有运行时路由审计、Windows 升级迁移、DPAPI 同用户恢复、多设备同店及单设备双店实机验收后才能合并或发布。