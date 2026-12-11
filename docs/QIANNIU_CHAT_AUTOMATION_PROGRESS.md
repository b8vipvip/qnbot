# Qianniu Chat Automation Progress / 千牛聊天自动化进度

# 2026-12-11 current release and unfinished acceptance (supersedes older baseline sections)

- Verified latest GitHub Release: `bot-v1.1.6699`, target/source SHA `33dff9477a8307f1cae532cb80f51f195fa19d49`, published 2026-12-11 05:52:36 UTC. Package size **12,618,850 bytes**, SHA-256 `c0b3e3b312025a0f88946604b554af26c89eb419c440b697e505239ba9a023ba`.
- Exact-head API CI `48722389532` success; Windows x64 build `48722389515` success; auto-update publication `48723906729` success. Earlier `bot-v1.1.6663` checkpoints are historical and must not be presented as the latest release.
- GitHub currently has no open Issue or PR. **Not closed by CI**: real Windows/Qianniu installation and buyer-message send/echo proof; 150+ Knowledge V2 full-corpus and checkpoint restart; multi-shop A→B→A and CDP/WebSocket reconnect/soak; concurrency, takeover, recall and anti-duplicate send; test-order durable recovery; Reception Agent live flow; GPTAuto Reconcile exact terminal lease.
- Do not automatically send real messages, trigger actual orders, install on user devices, or deploy production services. Field acceptance requires an explicit user-controlled environment and sanitized evidence.


Last updated / 最后更新：2026-12-10

本文件记录当前生产基线、源码已完成项、尚需真实 Windows/千牛验收的项目，以及本轮新增的只读诊断工具。所有状态区分“源码实现”“CI/构建通过”“正式发布”“真实客户端验收”，不能互相替代。

## 0. 2026-12-10 authoritative code and release status / 当前权威状态

> 本节为当前权威交付状态。源码实现、精确 SHA CI、Windows x64 构建、GitHub Release 和真实千牛环境验收分别记录，不互相替代。

- **产品源码 / Release target SHA**：`d569c51f74d7b4271b275b61329e14ccf30c25d0`（本轮后续文档同步为 docs-only，不改变产品 Release target）。
- **最新正式版本**：`bot-v1.1.6663`；GitHub Release tag `bot-v1.1.6663`。
- **上一正式版本**：`bot-v1.1.6661`。
- **Windows x64 安装包**：12,603,056 bytes；SHA-256：`fa7820ce9720e8c8f2d440e52479f16cb1a53a6a80f008cb9501ea6a473219ac`。发布资产包含 `qianniu-bot-x64.zip`、`update.json` 和 `qianniu-bot-rescue-update.ps1`。
- **精确 SHA 工作流**：API control plane CI run `48502545916` Success；Windows x64 release build run `48502545861` Success（31/31）；Publish Bot auto-update release run `48504568669` Success。三个工作流全部绑定同一产品 SHA。
- **API CI**：Fast Gate **2,670 passed / 71 skipped**；Windows Static Gate、Full Gate / Build Package **15/15**；control plane tests 和 Knowledge V2 bridge integration regressions 通过。
- **Windows x64 CI**：Release/x64 编译、ShopKey/会话学习、图片证据/条件式建议、Windows 生命周期、自动回复多买家并发、自动发货跨进程恢复、图片知识生命周期、WPF 知识中心、Knowledge V2 事实/作用域、SQLite 崩溃恢复和完整运行包校验/上传全部通过。
- **电视能力事实专项**：编译后的 Windows 测试确认无商品 ID 的电视能力问答可以使用已批准的无商品 ID 证据；`device_support` 与 `account_binding` 的能力/前提语义分别校验；“具体需确认是否支持绑定”不再被当作肯定事实。未证实 APP 安装、登录/绑定状态仍需独立证据。
- **冲突澄清**：核实建议可以通过冲突澄清门禁；只要答案仍含未证实的肯定支持主张，且冲突未解决，就继续阻止直接发送。
- **可编辑安全规则**：客户端「转人工策略」新增 AI 回复安全规则文本编辑器和恢复默认按钮；配置用于首次生成、校验重答和重复回复重生成提示。最终事实校验、隐私与未授权交易硬门禁仍由代码独立执行。
- **SQLite / 长期压力**：50,001 条知识完整语料；181.2 秒持续检索 10,250 次，最大 P95 0.54 ms；堆增量约 0.41 MB、Private Bytes 减少约 48.1 MB、句柄减少 11。
- **多店铺压力**：4 店 20,004 条记录隔离进程压力通过；编排墙钟约 4.01 秒，最大单店约 2.62 秒，峰值 Working Set 约 828 MB，Private Bytes 约 769 MB。
- **真实环境验收仍待执行**：在真实 Windows/千牛客户端安装 `bot-v1.1.6663`，重新测试消息 ID `本轮真实买家消息`、买家原话「支持电视么？」；确认候选、AI 生成、最终校验、发送队列和卖家回显完整闭环。此前 15:38:55 日志来自旧客户端 `1.1.6661`，不能视为新版本真实发送验收。
- **安装/部署边界**：正式客户端已发布，但没有对用户本地 Windows 客户端执行安装，也没有执行服务器部署或真实千牛消息发送。用户需在客户端「设置 → 关于与更新」检查并确认安装；更新器先校验 SHA-256、备份程序与用户数据，启动失败时回滚。
- **仓库状态**：最新 GitHub API 检查无开放 PR、无开放 Issue；本轮直接在 `master` 推进，没有新建分支或 Issue。

## Historical checkpoint — 2026-12-04 Knowledge Center 2.0 batch-search correction

- **Windows 知识记录工具栏调整**：移除依赖选中状态显示的“检索结果全选 / 取消选择 / 批量修改”按钮组；搜索输入框缩短为 176px，搜索框后常驻“搜索”和“批量修改”，再接状态与分类筛选。搜索支持按钮和 Enter；输入内容尚未提交搜索时，批量修改会提示先搜索，避免按旧结果误操作。
- **批量操作范围**：存在已提交关键词时，仅处理当前搜索结果，并遵循当前状态/分类筛选；没有关键词时，处理当前页面全部未删除记录，不受状态/分类筛选影响。操作前明确显示范围和记录数；仍使用逐条版本指纹校验与单事务全有或全无写入。
- **批量字段**：分类、风险等级、状态（正常使用 / 待确认 / 已停用）可在同一批量修改中调整；保留启用、停用、删除操作。批量状态改为“正常使用”不能绕过候选知识的证据审核；候选发布仍须使用单条“确认候选并入库”流程。
- **验证边界**：静态回归已同步更新；提交后检查 GitHub Actions 的 API 测试和 Windows x64 构建。真实千牛客户端界面仍需实机验收，不以源码提交或 CI 通过替代。

## Historical checkpoint — 2026-12-03 Knowledge Center 2.0 / 当前知识中心整改状态

- **知识中心 UI 整改（源码已提交，待 CI/Windows 客户端验收）**：主导航为总览、知识库、接待中心、质量与治理、回复与来源、更多工具；顶部全局搜索与刷新控件已移除，搜索下沉到各列表；移除 AI 一句话新增注入和知识列表“更多操作”；批量导入独立展示，批量修改对话框集中处理分类/风险、启用、停用和删除；批量选择工具仅在选中记录后出现，筛选条件改变时同步收起；移除与“待确认”状态重复的“学习候选”分类筛选；接待规则与高级流程覆盖的保存/放弃按钮仅在有未保存修改时显示，备份恢复和人工流程回滚下沉到高级维护区；质量、修订、治理、冲突/导入工具及回复溯源页统一接入共享按钮/输入样式，治理确认/停用/回滚与回复溯源操作按钮按选中记录动态显示。
- **Agent-first 接待**：Knowledge V2 Agent 内置问题理解、知识检索、图片/OCR/订单证据核验、人工纠正学习和流程生成。普通使用不要求用户添加接待规则、维护商品白名单或绘制流程；特殊店铺覆盖默认折叠，只有确有特殊约束时才打开。
- **学习发布边界**：有完整原始买家问题与后续人工回复证据的低风险 FAQ 可走证据门禁自动发布；通用 AI 建议仍 dry-run；付款、退款、账号和履约动作保持独立安全门禁。
- **编辑一致性**：知识详情、图片知识和高级接待覆盖均提供明确的保存/放弃行为；取消、刷新、远端删除和店铺切换不会静默覆盖尚未保存的编辑。结构化新增知识与批量智能导入走 add-only 写入和身份去重，不覆盖已有记录。知识列表支持检索结果全选、批量启用/停用/删除，以及版本指纹校验的原子批量修改。
- **店铺隔离**：导航、调试器、模拟器、结构化新增、接待覆盖及知识写入均绑定精确 ShopKey；Seller 与 ShopKey 不匹配或身份不稳定时拒绝读写。
- **数据完整性与规模**：原子事实投影绑定不可变修订和来源凭证；多设备独立原子编辑支持受限三方/修订链合并；删除墓碑参与导入和云同步抑制；历史学习的证据令牌/原始消息 ID 超过保存上限时降级候选并记录 overflow，不再截断后自动发布；Windows 工作流已配置 50,001 条 SQLite 语料及 180 秒持续检索/内存压力测试。
- **构建状态**：`7e41df2673afa6d8819f65e2f3deb58c3b0cf51d` 的 API CI 与 Windows x64 完整构建均通过；Windows 已通过编译、Knowledge V2 fact/scope 回归、SQLite 崩溃恢复、50,001 条记录/180 秒压力测试及完整运行包校验。随后提交的历史证据超限 fail-closed 修复 SHA `881c672993da458a4823b1639402376fa76a5d44` 的 API/Windows 工作流正在运行；当前稳定包 bot-v1.1.5165 尚不包含这些后续 master 修改。
- **真实验收边界**：CI 通过不等于真实千牛客户端验收。仍需在 Windows/千牛验证 150+ 条消息完整学习与重启恢复、双设备并发编辑收敛、A→B→A 多店切换、图片原始附件/OCR 端到端关联及人工接管/撤回/重试。
- **追踪规则**：历史统一追踪 Issue #366 于 2026-11-30 关闭；本轮没有新建分支或 Issue。后续继续在 master 推进，运行中的 CI 不作为阻塞其他代码工作的理由。

## 1. Current production baseline / 当前生产基线

- Repository：`b8vipvip/qnbot`
- Default branch：`master`
- Current product source / Release target：`d569c51f74d7b4271b275b61329e14ccf30c25d0`
- Latest stable Windows x64 release：`bot-v1.1.6663`
- Previous stable release：`bot-v1.1.6661`
- x64 package size：12,603,056 bytes
- x64 package SHA-256：`fa7820ce9720e8c8f2d440e52479f16cb1a53a6a80f008cb9501ea6a473219ac`
- Exact-SHA API CI：run `48502545916` passed.
- Exact-SHA Windows x64 build：run `48502545861` passed (31/31).
- Exact-SHA auto-update release：run `48504568669` passed; assets verified and published.
- 本次 Release 包含非断言式核实语句识别、设备能力证据适用范围、冲突澄清门禁一致性、AI回复安全规则可编辑配置，以及首次生成/重答提示统一。
- 50,001 条 SQLite / 180 秒压力、4 店 20,004 条记录隔离压力、完整 x64 包组装/校验均通过。
- 真实千牛买家会话验收尚待执行；正式发布不代表用户本地已安装或真实消息链已验证。

## 2. Completed source capabilities / 已实现的源码能力

### 2.1 Message ingestion and session identity
- 生产消息接收仍以注入脚本、WebSocket 41010、CDP/QN 事件为主。
- 买家文本、图片、订单等事件进入统一处理链；非买家会话隔离、精确消息去重和会话身份校验已实现。
- 多店运行时协调器以 ShopKey、物理 CDP SessionId、TargetId 和聚焦 WebView 证据仲裁活动店铺；不允许仅凭卖家昵称授权跨店操作。
- CDP 关闭会话会释放对应 client、等待请求和店铺偏好；重复页面按店铺身份保留必要的可恢复 standby。

### 2.2 Generation and reliable send
- 买家 burst coalescing、generation cancellation 和绝对生命周期 watchdog 已实现。
- generation 从 `BuyerActionAccepted` 起登记；55 秒绝对期限覆盖 Observed/Coalescing/Processing/Generating/Ready/Sending/Waiting 整个生命周期，只有终态才移除。
- CDP execute gate 排队上限约 1.5 秒；active buyer 确认有 9 秒总 wall-clock deadline。
- 正常文本 AI 预算约 50 秒；accepted generation 的绝对年龄门禁覆盖到 Ready/Sending/Waiting。
- CDP execute gate 有界等待；发送前验证 seller/buyer/current conversation 和 ShopKey。
- Bot-owned exact draft、可信提交证据、卖家 echo / delivery verification 和防盲目重复发送已进入生产链路。
- 平台提醒、人工接管、stale generation 和不确定提交保持 fail-closed。

### 2.3 Knowledge V2 and conversation learning
- 会话静默 5 分钟后进入完整历史复盘；远端历史分页、时间线和 Bot 卡片使用同一 ShopKey 范围。
- 完整历史缺失、消息数不一致、时间戳未知或知识语料版本漂移时 fail-closed。
- Knowledge V2 全库按批次对照，记录消息/语料覆盖率、批次检查点、模型/协议、版本指纹及候选证据。
- 上游错误按 ShopKey 熔断并支持断点续跑。
- **Knowledge V2 真人证据 FAQ 自动新增已启用**：AI 生成标准问法、答案和别名；必须绑定同店铺买家原始消息与非 Bot 人工回复的千牛原生消息 ID，通过完整历史、全量语料稳定指纹、内容安全、去重、原子事务、回滚记录和治理审计后，直接发布到正式库，不需要人工确认或灰度。
- 高置信真人纠正按知识 ID、原答案、消息证据和版本指纹执行自动修订；没有完整证据的通用会话建议和回复风格仍保持 dry-run。
- 高风险店铺规则、账户、付款、隐私和履约事实仍由独立业务流程处理，继续 fail-closed。

### 2.4 Multi-shop and catalog
- #426：CDP 身份切换、旧队列/迟到帧隔离。
- #429：ShopKey 私有配置、证据账本和流程草稿校验。
- #430：新店中性默认、旧店策略兼容和缓存生命周期。
- #431：Knowledge V2 熔断、完整语料断点和并发门资源管理。
- 商品目录刷新已使用稳定 ShopKey、权威 CDP 会话和响应后的 SessionId 复核；后台刷新不切换当前千牛工作台。

### 2.5 GPTAuto / release
- Reconcile 能按实际发布工作流发现 `Publish Bot auto-update release`。
- 手动发布按精确 source SHA 选取成功的 Windows x64 构建。
- 发布运行通过 workflow ID 和源 SHA display_title 关联；动态名称不再被静态工作流名称条件误过滤。
- 这些是发布流程代码门禁；仍需一次新的 Reconcile 任务真实派发并获得终态证据。

## 3. Environment-only acceptance / 仅需真实环境验证（非代码未完成项）

### P0 — Message channel and mirror
关联原 Issue：原 Issue #307

> 下列项目需要真实千牛账号/设备/买家会话，是环境验收，不阻塞已提交代码的完成状态。

- 安装最新正式版 `bot-v1.1.6663` 后，优先复测消息 ID `本轮真实买家消息`（买家原话「支持电视么？」）；确认 Knowledge V2 候选、AI 生成、事实校验、发送队列和卖家回显完整闭环。
- 最新正式版运行时，确认买家消息可收到正确 buyer + 正文。
- 检查 Bot Web 历史消息首次同步后持续显示，切换买家不串屏。
- 断线重连、千牛重启、多个窗口/账号切换后不丢失、不重复。
- 诊断 `AliRender --render_id=bench_im`、CDP target、`window.imsdk` / `invoke` / `on`、本地 41010 listener。
- 历史 #307 的千牛版本/设置线索不是当前版本验收证据。

### P1 — Multi-shop and lifecycle
- #426：店铺 A→B→A、同昵称不同店、物理 WebSocket 切换、旧 session 迟到帧。
- #429：同昵称多店、v1→v2 禁用态迁移、私有配置备份/恢复、外部进程修改后及时生效、证据撤回记录。
- #430：新店中性默认、升级保留旧配置、危险动作默认关闭。
- #341：多标签/多窗口循环后重复 standby 通道、订阅数量、内存/句柄/线程趋势；固定回复同义编译失败不能改变用户原文或触发错误发送。
- 以上必须以真实客户端和长时间运行结果验收，不能只看 CI。

### P1 — Knowledge V2 full learning
关联原 Issue：原 Issue #339 和 #431。

- 150+ 条真实测试会话完整历史；全部知识条目逐批覆盖，不能只分析检索命中片段。
- 重启后复用有效检查点；知识库修订漂移后必须重新分析。
- 模拟/观察 502、503、scheduler invariant 错误；确认 ShopKey 独立熔断、冷却、半开探测和重启恢复。
- 证明人工证据 ID 属于当前完整时间线；弱证据/高风险候选拒绝。
- 完整语料且证据充分的低风险真人 FAQ 新增/纠正写入已启用，并经过来源绑定、版本指纹、事务、审计和回滚门禁；通用未验证建议与回复风格画像仍 dry-run，高风险业务动作继续 fail-closed。

### P1 — General reception workflow Agent
关联原 Issue：原 Issue #346。

- Reception Agent 已改为 ShopKey 隔离的 v2 active catalog（PR #442 已合并）；通过结构校验后由 Agent 直接发布，无需管理员审批或强制灰度。
- 发布事务具备目录 revision CAS、单调 flow_version、不可变历史快照、自动回滚和旧 draft v1 文件迁移。
- 流程动作限制为等待、补充证据、转人工、只读查询和受现有发送门控约束的回复意图；目录不能授予付款、充值、退款、账号修改或实际履约权限。
- Reception Agent 运行时已接入买家消息、图片/OCR 观察、已验证的非终态订单快照及受限账户证据观察；状态转换、持久检查点、重启恢复和异常回滚有代码/运行测试覆盖。真实店铺流程执行仍属于环境验收，不作为代码未完成项。

### P1 — GPTAuto Reconcile end-to-end
- 在修复后的 master 上真实 dispatch 一次 Reconcile。
- 验证源 SHA、Windows 构建关联、发布工作流动态 display_title、Completion Lease 最终状态。
- Observer 成功或 Executor workflow 启动都不能单独视为任务完成。

### P1 — Product catalog runtime
- 真实在线店铺验证完整目录/部分目录合并、手动刷新、断线重连恢复和多店切换不串店。
- 确认后台刷新不会切换用户当前千牛工作台。

## 4. New read-only Windows diagnostics / 新增只读 Windows 诊断工具

脚本：`scripts/Invoke-QnBotAcceptanceDiagnostics.ps1`

在仓库根目录运行：

```powershell
powershell.exe -NoProfile -File scripts\Invoke-QnBotAcceptanceDiagnostics.ps1
```

默认输出到：

`%LOCALAPPDATA%\QianniuAiBot\diagnostics\`

报告包括：
- Windows / PowerShell / .NET Framework 版本；
- Bot、AliWorkbench、AliRender、wwcmd 进程数及资源指标；
- 是否找到 `--render_id=bench_im` 渲染进程，并区分进程命令行可见/不可见；
- Bot 产品版本优先从安装包根目录 `release-info.json` 读取，程序集 `1.1.0.0` 仅作为兼容回退；同时输出 Release tag 与源 SHA；
- 本地 41010 WebSocket listener、loopback 可达性及进程归属；
- 未确认 bench_im 身份时，只列出千牛进程拥有的 loopback 监听候选端口，不连接探测；
- 能够唯一关联时，通过 loopback CDP 只读检查页面 `document.readyState`、`typeof window.imsdk`、`invoke`、`on` 和 loginID/QN 是否存在；
- JSON 与 Markdown 两种报告。

隐私与安全边界：
- 不读取或导出聊天正文、客户昵称、订单、Cookie、Token、原始日志、截图、完整命令行或页面 URL。
- 命令行仅在内存中用于识别 renderer 和调试端口，报告只保存布尔值/端口号。
- 只连接 `127.0.0.1`，CDP 只执行属性类型/布尔值读取，不发送消息、不修改设置、不停止进程、不上传文件。
- 如果 CDP 目标无法唯一关联，工具跳过探测并明确报告，不猜测页面身份；命令行不可见会显示为 indeterminate，而不是误报为未发现。
- 该工具不能证明真实消息已送达；真实买家消息、切店、重连和知识学习仍需现场验收。

已有可选长时采样脚本：
- `scripts/Collect-QnBotMemory.ps1`：只读采样系统/进程内存、CPU、句柄和线程；同时按采样周期读取 Bot 的伪名化 `runtime-snapshot.json`，记录店铺 owner 会话变化、重复/未映射会话、standby 能力、Bot 进程重启，以及活动店铺/会话引用和最近 5 秒的前台焦点证明。每次验证过的前台会话变化都会异步刷新只读快照，避免 30 秒周期采样错过 5 秒焦点证明；活动店铺序列只在焦点证明有效且活动 session 与已连接、已初始化的权威 owner 一致时计入，进程重启会重置序列，避免把旧焦点或 standby 误判为 A→B→A。
- Knowledge V2 云同步服务写出 `knowledge-v2-sync-snapshot.json`，仅含 ShopRef、云端 revision、记录数、截断指纹、收敛状态和最近同步状态；采样脚本会校验它与当前 Bot 进程身份一致后再记录。
- Knowledge V2 全量学习服务写出 `knowledge-v2-learning-snapshot.json`，仅含会话/店铺伪名、历史消息数量、语料记录数、已审查记录数、批次完成数、覆盖率、断点恢复次数和指纹前缀，不包含聊天正文、买家昵称、卖家昵称或知识内容。
- 150+ 消息验收：检查 `KnowledgeV2LatestHistoryMessagesInWindow >= 150`、`KnowledgeV2LatestCorpusComplete=True`、`KnowledgeV2LatestRecordsReviewed = KnowledgeV2LatestCorpusRecords`、`KnowledgeV2LatestBatchesCompleted = KnowledgeV2LatestBatchCount`。重启恢复验收还需看到 `KnowledgeV2LatestResumeCount` 增长，并在最终完成后重新满足上述完整性条件。
- A/B 切店与重连采样示例：`powershell.exe -NoProfile -File scripts\\Collect-QnBotMemory.ps1 -Minutes 60 -IntervalSeconds 5 -ScenarioTag shop-switch`。运行期间手动执行 A→B→A 切换和断线重连；CSV 的 `RuntimeActiveShopSequence` 应出现 `shop#…>shop#…>shop#…` 且首尾引用相同、`RuntimeActiveShopTransitions` 至少为 2；每次计入的切换都要求 `RuntimeActiveFocusProofFresh=True`。同时检查 `RuntimeShopOwners`、`RuntimeDuplicateSessions`、`RuntimeUnmappedConnectedSessions`，并确认断线后 owner 重新连接。5 秒采样是为了不漏掉 5 秒有效期的焦点证明。
- 跨设备 Knowledge V2 对比：在两台设备分别运行 `Collect-QnBotMemory.ps1`，完成真实双设备编辑/同步后，使用 `scripts/Compare-QnBotKnowledgeV2Devices.ps1 -DeviceACsv <设备A的CSV> -DeviceBCsv <设备B的CSV>`。若任一设备采样了多个店铺，再分别传入该设备自己的 `-DeviceAShopRef` / `-DeviceBShopRef`。比较器要求两个快照均为 fresh、采样时间距当前不超过 15 分钟且彼此相差不超过 5 分钟、云 revision 和本地/云端指纹一致且两端 Converged=True 且各自 Syncing=False；它不会把设备本地 ShopRef 当成跨设备身份，也不会读取或输出原始 ShopKey、买家消息或知识内容。
- `scripts/Collect-QnBotGcTrace.ps1`：管理员权限下有界 CLR GC ETW；ETL 可能含同机其他 .NET 程序事件，分享前需自行审查。

### 4.1 2026-11-20 Windows diagnostic follow-up

- Stable client baseline: `bot-v1.1.2481`, release target `35f5ed0138eba56e3f341915b7e2a800c102007d`. 
- The uploaded runtime sample had one connected authoritative session, no duplicate standby, and Bot-owned loopback WebSocket 41010. It did not identify a bench_im renderer or unambiguous CDP endpoint.
- Corrected the runtime snapshot counter so `RecoverableStandbySessions` counts actual duplicate standby sessions that also advertise recoverable capability; `StandbyCapabilitySessions` separately counts all capable sessions, including the owner.
- Follow-up diagnostics now report AliRender command-line visibility, tolerate quoted renderer/debug-port arguments, list Qianniu-owned loopback listener candidates without probing them when bench_im identity is unknown, and read product version/tag/source SHA from the package-root `release-info.json` instead of presenting the assembly compatibility version as the product version.
- The diagnostic follow-up source/tests were validated on exact SHA and included in `bot-v1.1.2470`; they are not included in `bot-v1.1.2460`. `bot-v1.1.2481` retains those diagnostics and adds the later multi-shop identity and alias-cache fixes.

### 4.2 2026-11-20 continued repair

- GPTAuto Reconcile recovery: Executor no longer treats an old `gptauto-reconcile-dispatched` comment as terminal proof. It skips a recovery dispatch only when the matching task has a durable `Completion Lease is RELEASED`, `Terminal state: DONE`, and exact `Merge SHA` receipt. Otherwise it re-dispatches and updates the existing handoff comment.
- At the time of this 2026-11-20 update, PR #434 task `GA-ddf0aa319783` (merge SHA `483b07f03eeeeef5e9339b286d2c179378489ccc`, `release_required=false`) remained ACTIVE after Reconcile run `44677995005` failed during terminal capture because it searched only for canonical PR workflow `CI`. The task was later recovered to terminal DONE with Completion Lease RELEASED on 2026-11-21; see section 4.3.
- Knowledge V2 write gate: base session suggestions and reply-style profile updates are now both blocked unless the full Knowledge V2 corpus analysis completes with a stable source revision. Incomplete coverage/version drift cannot write any learned content. `EnableAutomaticWrites` remains hard-disabled.
- Virtual-goods delivery recovery: read-only verification now classifies seller/ShopKey identity failures and exceptions as `ConfirmationUncertain`, so repeated read-only failures reach the existing five-attempt manual-review path instead of retrying forever as generic Deferred. The consumed confirmation ledger remains a no-repeat barrier; this does not authorize another confirmation click.
- Validated product-source SHA: `8fc1c21440f351ce336a58f2751ef16afae4cd97`. API Full Gate passed: Fast Gate `1682 passed, 16 skipped`, API package tests `141 passed`, Windows Static Gate passed, and Windows x64 build `44752223276` completed successfully. Documentation-only handoff updates followed this source SHA.
- Release `bot-v1.1.2470` was published for exact product-source SHA `8fc1c21440f351ce336a58f2751ef16afae4cd97`; x64 package SHA-256: `30ac46a1791f986e05bc836adcd67a7d74ef9db6d88d22705aa66539bc419830`. These fixes are included in 2470, but local installation and real Qianniu runtime acceptance remain unverified.

### 4.3 2026-11-21 continued repair

- **Buyer identity alias cache**: replaced TTL-only cleanup with a bounded cache policy. Cleanup starts at 5,000 entries and evicts least-recently-used mappings toward 4,000; a single interlocked cleanup runs at a time, updates share a record lock, and key/value removal is conditional. This prevents fresh aliases from growing without bound and avoids scanning the whole dictionary on every message once the cache is back under the threshold.
- **Multi-shop message identity**: buyer inbound messages and seller echoes now validate the seller endpoint and login nickname; when stable seller TargetId is available, conflicting endpoint/login TargetIds are rejected even if the visible nickname matches.
- **Timeline shop scope**: `ConversationContextStore.RefreshAndRecord` now rejects writes when the message seller cannot be resolved to the ambient ShopKey, and skips ambiguous seller identity instead of creating a synthetic unresolved timeline entry.
- **GPTAuto historical Reconcile**: fixed the Executor so an old dispatch marker is not treated as terminal proof. Added task-aware Reconcile run titles and a temporary exact-evidence recovery workflow. It re-dispatched PR #434 task `GA-ddf0aa319783` only after current master API/Windows gates, exact PR-head API/Windows gates, exact merge-SHA CI, and an ACTIVE lease were verified. Reconcile run `44858934200` completed successfully; Completion Lease is RELEASED, Terminal state is DONE, Merge SHA is `483b07f03eeeeef5e9339b286d2c179378489ccc`. The one-time recovery workflow was removed after the task closed; generic Executor recovery logic remains.
- **Exact-SHA validation**: release source SHA `35f5ed0138eba56e3f341915b7e2a800c102007d`; Fast Gate `1686 passed, 16 skipped`; API package tests `141 passed`; Windows Static Gate passed; Windows x64 build `44858618045` succeeded. Post-release cleanup master SHA `5fce1c3869b19dd044cd4d39db31ae9456df1b64` also passed API Full Gate and Windows x64 build `44859065309`.
- **Stable release**: `bot-v1.1.2481` published for exact source SHA `35f5ed0138eba56e3f341915b7e2a800c102007d`; x64 package SHA-256: `126e6c96545dd962c0e33c7626575106dda457c19b83732d0c3746ba22183abf`. The fixes above are included in this release. Local installation is not verified.
- **Still requires real Windows/Qianniu acceptance**: bench_im/CDP target identification, A→B→A multi-shop switching and reconnect stability, 150+ message Knowledge V2 full-corpus learning/checkpoint recovery, real order auto-reply/auto-delivery recovery, and Reception Agent approval/authorization/publish/rollback. At this 2026-11-21 checkpoint, the new FAQ auto-publish path had not yet landed; section 4.5 records the later master release. High-risk order operations remain fail-closed. Issue #366 stays open.

## 4.4 2026-11-22 Knowledge V2 AI auto-publish implementation

Historical pre-merge implementation snapshot. Its former branch status is superseded by section 4.5, which records the direct master commits and stable release.

- The new FAQ pass asks AI to generate a canonical question, answer, aliases and keywords instead of returning only source-message IDs.
- Each generated record must still cite one exact buyer message and one later non-Bot human seller reply from the same complete ShopKey transcript. AI-generated text is checked against the source pair; unsupported numeric facts, PII, high-risk/dynamic business facts, prompt injection and unrelated aliases/keywords are rejected.
- Safe FAQ records are committed directly to Knowledge V2 as enabled `active` production records. There is no human approval queue and no gray rollout for this narrow path.
- The write path performs a second ShopKey and corpus-fingerprint check under the repository lock, source-pair idempotency, title/alias collision detection, one-transaction record + rollback-revision persistence, readback verification, legacy mirror, incremental retrieval-index refresh and governance audit.
- AI auto-published provenance is distinguished from explicit human-confirmed provenance so the record remains production-approved without falsely claiming an operator approved it.
- Generic session suggestions without a valid buyer/human evidence pair, style changes and workflow proposals remain outside this direct-publish path. Order/payment/account/fulfillment actions continue to use their independent fail-closed authorization logic.
- Prompt version/checkpoint version was bumped so old ID-only candidate checkpoints are not reused as AI-generated knowledge.
- At the time this section was written, exact-SHA CI/Windows validation and release were still pending; those gates and the stable release are recorded in section 4.5.

## 4.5 2026-11-22 master auto-publish, retrieval hardening and stable release

- Knowledge V2 AI auto-publish is now on master: the dedicated FAQ pass generates the canonical question, answer, aliases and keywords, but every published record must cite the original Qianniu-native buyer-message ID and later non-Bot human-reply ID from the same complete ShopKey transcript. The AI-generated content is checked against the source pair; unverifiable rewrites fall back to the original buyer question and human answer.
- The narrow FAQ path writes directly to active production Knowledge V2 with a rollback revision, exact corpus-fingerprint CAS, source-pair idempotency, collision checks, readback verification, legacy mirror, immediate retrieval refresh and governance audit. It does not require human approval or gray rollout. Generic session suggestions and style changes remain dry-run; high-risk order/payment/account/fulfillment actions remain fail-closed.
- Additional retrieval bypass fix (a3b6697c363df6c540266a2629568e21d7ee062b; regression test ad8575dc5dc37d45c9fa10d019a64ba5c8529551): auto-published human-evidence records can now enter production ranking only through an exact saved title/alias or the strict semantic gate (score, alias, predicate, intent, confidence, entity/subject, standalone and risk checks). The generic production fallback can no longer bypass that gate.
- Exact-head API control-plane CI on ad8575d: success, Fast Gate 1797 passed / 16 skipped, Windows Static Gate and Full Gate / Build Package succeeded. Run ID: 44998075693.
- Exact-head Windows x64 release build: success, including PowerShell 5.1 checks, lifecycle regression tests, MSBuild x64, complete package assembly and verification. Run ID: 44998075683.
- GPTAuto Observer/Executor runs succeeded. Stable release: bot-v1.1.2821, target ad8575dc5dc37d45c9fa10d019a64ba5c8529551; x64 package SHA-256: 33b5ba7557af5d422c1534746f92c741400dbab4689588977d705ff471333ddd. Release tag: bot-v1.1.2821.
- This verifies source, tests, Windows build and release packaging only. Real Windows/千牛 validation remains open: 150+ messages and full-corpus resume, cross-device sync, multi-shop identity switching, manual takeover/automatic reply races, live test-order delivery recovery, long-running WS/CDP stability and Reception Agent authorization/publish/rollback. Issue #366 remains open until these runtime gates have evidence.


## 4.6 2026-11-22 additional reliability fixes and Knowledge V2 cloud CAS

### Windows client fixes included in stable release bot-v1.1.2832
- **Bot Web sync acknowledgement race**: pending command-result snapshots are taken under a per-shop lock; writes and acknowledgement use the same lock; a successful sync removes only the exact result object that was sent. A duplicate/newer result with the same command ID can no longer be deleted by an older in-flight acknowledgement.
- **Legacy auto-delivery recovery**: a queue record loaded without ShopKey is no longer permanently stranded just because the shop was offline or ambiguous during startup. Each retry attempts the unique seller-to-shop resolver; only an exact, unambiguous ShopContext can rebind the record. The queue key and ShopKey are atomically persisted before any order preflight. Same-order collisions remain deferred.
- **Legacy confirmation ledger**: completion resolves both current ShopKey and legacy seller/order barrier records, but does not delete the durable at-most-once barrier.
- **Auto-reply final gate**: if recent conversation history or the typed human-takeover event stream cannot be read, the final relevance check now suppresses sending rather than fail-open allowing a potentially stale or duplicate reply.
- **WS/CDP standby retirement race**: duplicate retirement is serialized with shop-session promotion; retirement revalidates connected state, exact duplicate ShopKey mapping and non-authoritative ownership; retiring standby sessions cannot be promoted while a retire command is pending. This prevents a stale duplicate-close command from closing a page after it has become the authoritative session.
- Windows x64 build exact source a3d27378bbae032317d54ede848f9b316d769534 succeeded; Release bot-v1.1.2832 published. Package SHA-256: 0b8dc64a614c7678549098e8d7417a4c7ac1dc3d0e447a2185663b920d3c76a7. Build run ID: 45000146254.

### Knowledge V2 web/cloud consistency fix on current master
- The web editor previously performed unconditional whole-corpus writes. Two devices editing from the same stale snapshot could silently overwrite one another.
- Web PUT now requires `expected_revision`; the service performs an atomic SQLite revision compare-and-swap and returns HTTP 409 with the current revision on conflict.
- The web client remembers the loaded revision, submits it with every edit, refreshes the latest cloud records on conflict and leaves the editor open so the user can reapply the change. The UI also retains the actual revision while filtering the list.
- Updated the static asset cache version to v11 so browsers do not continue using the old no-CAS editor.
- This web/API fix is on master and is **not part of the Windows x64 ZIP**; it requires the API control-plane service/static assets to be deployed.
- Current master API CI on d1a6885f28fb210421ca968a529a519c6ea8c499: Fast Gate **1803 passed / 16 skipped**, Windows Static Gate success, Full Gate / Build Package success (**143 passed**). GPTAuto Observer success.

### Remaining runtime boundary
- Real two-device synchronization and concurrent edit testing are still required to verify deployed API behavior and actual Windows client convergence.
- Real 150+ message full-corpus learning/restart recovery, multi-shop A/B/A, WS/CDP long-running stability, human takeover races, real test-order delivery recovery and Reception Agent trusted approval/publish/rollback remain open under Issue #366. CI and release packaging are not runtime acceptance.

## 4.7 2026-11-22 continued reliability and cloud consistency review

### Knowledge V2 data integrity
- **Full semantic conflict comparison**: cloud/local records sharing an ID are now compared across subject, predicate, aliases, entities, conditions, exclusions, required context, product IDs, short answer, risk, source provenance, authority and confidence, in addition to title/answer/status/type/intent/enabled. A semantic difference becomes a disabled review candidate instead of being silently discarded.
- When semantic content matches, monotonic counters are merged by max and CreatedAt/UpdatedAt/LastVerifiedAt metadata is reconciled without creating unnecessary conflict candidates.
- **Cloud revision namespace reset recovery**: if a token rebind or server-side state reset causes cloud revision to fall behind the local checkpoint, the client first backs up the complete local corpus, resets only the local sync checkpoint, and re-enters revision negotiation. Existing cloud records are merged on the next poll; local-only facts are preserved as disabled conflict candidates. It no longer retries forever on a permanent revision rollback.
- **Non-finite score protection**: API runtime settings reject NaN/Infinity; record Authority/Confidence must be finite and within [0,1]; record IDs must be unique; text/list/boolean/date fields are type-checked before persistence. Smart Import, one-line AI import, repository normalization, confidence policy, feedback and reply-score clamps reject or normalize non-finite values.
- Web Knowledge V2 PUT still uses expected_revision CAS (HTTP 409 on stale edits). The API runtime sync route is covered by the existing global shop-binding middleware installed in bootstrap; a separate missing ShopKey-binding defect was not present.

### Validation and release
- Current master: e13701b6711646f0090d36224f772413c062ddc6.
- API CI exact-SHA Fast Gate: **1808 passed / 38 skipped**; Windows Static Gate success; Full Gate / Build Package: **151 passed**; the added Knowledge V2 bridge integration regression suite: **30 passed**.
- Latest stable Windows x64 release: **bot-v1.1.2869**, source bce2fbdd0b257b1d098886cf64bb36d45fdce3fd, build run 45004427073; package SHA-256: 7302cbc9f9aa18a8d84c2244ebb5dabfbaae0e0d56ae32974564b14d9929373a. The source is a descendant of the earlier cloud-reset fix commit 075000816cd62e286a2288463efff1a1574ea577 and includes the Windows-side fixes through the verified build.
- The latest API schema/finite-validation changes and the new Full Gate integration-test step are on master; they are **not part of the Windows ZIP** and require deployment of the API control-plane service. No new Windows product-code changes were made after the bot-v1.1.2869 source.
- The full release list was compared by commit ancestry: bot-v1.1.2869 is four commits ahead of bot-v1.1.2865, not a source rollback.

### Remaining runtime boundary
- Issue #366 remains open. CI/build success does not prove real Qianniu behavior.
- Still requires real 150+ message/full-corpus learning and restart recovery, two-device convergence/concurrent edits, multi-shop A→B→A and WS/CDP long-run stability, human takeover/withdrawal/retry races, and real test-order delivery recovery.
- Reception Agent autonomous publication and rollback are merged in PR #442 and included in bot-v1.1.3117; the remaining boundary is the runtime state-machine/evidence adapter and real Windows/Qianniu acceptance, not an administrator approval identity.

## 4.8 2026-11-23 Reception Agent autonomous publication policy

- PR #442 merged the versioned active catalog into master at `ac17e76dae53d3318c208139efd46f8e7249b987`; the implementation is included in stable client `bot-v1.1.3117`.
- A schema-valid publish immediately updates the active version; no administrator approval identity, approval token, or mandatory gray rollout is required.
- The publish operation uses ShopKey-scoped storage, cross-process locking, revision CAS, monotonic per-flow versions, immutable published-history snapshots, and a rollback that creates a new revision.
- Existing v1 draft files are migrated to active v2 only after validation; the original file is retained.
- Follow-up PR #443 merged the exact-ShopKey multi-shop fix: each catalog operation resolves one ShopContext once and reuses it for active catalog, legacy migration, history snapshots and rollback paths.
- Catalog actions remain constrained. Workflow publication does not grant payment, recharge, refund, account mutation, or fulfillment authority. Reply intents still pass through the existing canonical send pipeline.
- At this checkpoint the AI workflow generation/runtime adapter had not yet landed; see section 4.9 for the follow-up implementation and the remaining real Qianniu acceptance.



## 4.9 2026-11-23 Reception Agent AI auto-publish and runtime execution

- The follow-up branch `feat/reception-agent-auto-publish-runtime` connects `ConversationSessionLearningService` workflow proposals to `ReceptionWorkflowCatalogService.Publish`; no administrator approval or manual activation is involved.
- The AI receives alias-only evidence context: buyer messages (`M*`), recent image/visual/OCR observations (`V*`), and same-buyer ShopKey-scoped latest nonterminal order snapshots (`O*`). Raw message IDs and order IDs are not sent to the model.
- Publication requires confidence >= 0.90, exact Seller/ShopKey, real buyer/human evidence and a verified order snapshot. The Agent no longer requires a manually configured product whitelist or product-rule prerequisite; product/object scope must still be grounded in and validated against source evidence, and ambiguous or unscoped objects remain fail-closed. REPLY steps must point to an actual human reply; ASK_EVIDENCE is limited to safe evidence requests. Payment, recharge, refund, account changes and fulfillment are not publishable actions.
- Runtime executes through the canonical text and vision pipelines. It does not send directly; existing manual takeover, relevance, identity, deduplication, business output and pre-send guards remain in force. State transitions commit only after canonical send success.
- A per-ShopKey durable runtime file stores buyer/message hashes, flow version/state, pending-send and delivery-uncertainty markers, and fault counters. It restores after restart, repairs stale flow versions and expired states, and avoids automatic resend after uncertain delivery.
- Publish/rollback invalidate the local runtime index; other processes detect catalog revision changes. Three deterministic runtime faults for the same flow/revision within ten minutes trigger expected-revision CAS rollback if a valid prior snapshot exists.
- HANDOFF is publishable only when a shop notification channel is configured and queues a ShopKey-bound notification. READ_ONLY_TOOL remains fail-closed and is not auto-generated.
- This is code-level implementation pending exact-SHA CI and Windows build; it is not evidence of real Windows/Qianniu acceptance. Live same-nickname multi-shop A→B→A, restart, image/OCR progression, handoff notification, long-running operation and test-buyer workflows remain required.

## 5. Validation and release rules / 验收与发布规则

1. 源码修复必须有回归测试；Windows 专属脚本必须通过 Windows PowerShell 5.1 parser。
2. CI 和构建必须针对精确 master SHA 通过。
3. Windows/千牛行为、消息投递、真实 CDP 目标和资源趋势必须由真实运行证据验证。
4. 诊断报告先由用户检查，脱敏后再提供；不要求上传原始日志或客户数据。
5. Knowledge V2 真人证据 FAQ 自动新增已在 master/稳定版启用：满足原生消息证据、完整覆盖、版本、内容安全、去重、原子写入和审计门禁后直接发布，不需要人工确认或灰度。通用 AI 建议和风格学习仍 dry-run；高风险接待流程动作继续 fail-closed。
6. 发布与生产安装是不同动作；GitHub Release 不能替代用户确认安装或部署。
7. 历史统一追踪 Issue #366 已于 2026-11-30 关闭；继续直接在 master 推进，不新建普通 Issue 或分支。

## 6. Next execution / 下一步

1. 安装 `bot-v1.1.6663` 并复测真实消息 ID `本轮真实买家消息`、买家原话「支持电视么？」；完整核对知识候选、AI答案、最终校验、发送和回显。
2. 在真实千牛会话中完成 150+ 条消息、完整 Knowledge V2 语料覆盖、重启断点恢复及跨设备同步验收。
3. 完成同昵称多店铺 A→B→A、WebSocket/CDP 断线重连和长时间运行验收。
4. 验证自动回复的人工接管、撤回、失败重试、并发与防重复发送。
5. 使用测试订单验收自动发货的状态核验、崩溃恢复和防重复确认；验收后运行 `powershell.exe -NoProfile -File scripts\\Invoke-QnBotAutoDeliveryDiagnostics.ps1 -OutputDirectory .\\acceptance`，检查四个持久状态文件均为 readable，pending/intent/uncertain 与 ledger resolved/unresolved 计数符合预期，且 `SafetyAssessment` 不为 `REVIEW_REQUIRED`。报告只包含聚合计数，不包含 ShopKey、店铺昵称、买家姓名、订单号或事件正文。
6. 对 Reception Agent 已实现的状态机进行真实千牛图文/订单流程、同昵称多店铺、重启、转人工通知、异常回滚和长期运行验收；另行完成 GPTAuto Reconcile 真实终态验收。


### 2026-11-26 — acceptance evidence integrity

- Memory sampler projects process rows onto the system CSV header so per-process CPU, memory, handle and thread rows are not lost on append.
- Cloud-sync and full-corpus-learning diagnostics now share the runtime snapshot's process-local HMAC ShopRef format. Older 10-hex-digit sync aliases are not accepted by the comparator; collect new samples after updating.
- The comparator evaluates the newest system row rather than an earlier successful row, rejects identical CSV content, requires 16-digit fingerprint prefixes and successful last sync status. The sampler treats individual shops with no successful sync in the past 180 seconds as not converged, even when another shop keeps the snapshot file fresh.
- Matching fingerprints are evidence of convergence for the operator-selected shops, not independent proof that the two files originate from different physical devices or that the shops are the same. Use independent captures from the intended shops.

- Auto-delivery diagnostics now require a durable `ResolvedAt` timestamp: `intent_persisted` and `migrated_pending_intent` are unresolved even if the task is absent from the queue. Regression covers this ledger-only recovery state.
## 7. 2026-12-04 continued Knowledge V2 correctness and editor recovery

### Code fixes committed directly to master
- **Semantic direct-answer gate**: intent and predicate precedence now resolve overlapping phrases consistently (time-qualified refund questions, payment-method questions, purchase flow and troubleshooting). Product-bound direct answers require production-approved Knowledge V2 records; generic reference nouns do not count as concrete product identity, and a capability target such as a phone does not become the product subject.
- **Context fallback**: discourse-leading questions such as “那价格呢” remain contextual even if history loading fails. Contextual rewrites now require actual stored or turn context; absent history is not fabricated.
- **Fixed reply preset persistence**: save/delete operations persist a candidate catalog before replacing the in-memory catalog. The visible list is updated before readback so a transient read failure cannot leave a stale deleted row. Delete is disabled without a selected saved preset. Search filtering preserves the editor identity; it no longer turns an edit into a duplicate new preset.
- **Knowledge detail editor**: discard confirmation no longer clears the dirty marker by itself. The editor is reset only after the replacing action is confirmed; refresh failure keeps unsaved state visible. New-record, batch-promotion and batch-edit flows preserve edits if the operator cancels the final confirmation. A failed list refresh disables bulk mutations until a successful reload rebuilds the current list and fingerprints.
- **Image knowledge editor**: OCR, save and delete are serialized. OCR uses a captured image path and generation guard; editing, filtering and selection are disabled while OCR/persistence is active. Image save success is distinguished from the later evidence-revocation reconciliation step, so a committed image is not incorrectly reported as unsaved when the idempotent revocation retry fails.
- **Reception rules/workflow editors**: refresh/discard/restore keep dirty state until authoritative data has been read and parsed. A failed refresh no longer leaves stale form contents marked clean; successful restore invalidates the old fingerprint until readback succeeds.
- **Release pipeline**: when an older release candidate's exact-SHA API run is cancelled by a newer master commit, the workflow waits for the newer master's exact-SHA API and Windows gates. It skips the stale release only after both newer gates succeed; a failed newer gate remains a hard failure.
- Regression coverage was added for the above state transitions, operation races and release-gate behavior.

### Build and deployment boundary
- The last stable release before these changes was **bot-v1.1.5466**, targeting source 280fc4a4cca184ecec80e24a8f0dd76696cc0d36. It does **not** contain the later 2026-12-04 commits in this section.
- The newest master changes must pass exact-SHA API CI and Windows x64 build before a new release is published. Do not use an older successful SHA as evidence for the newest source.
- No new branch or Issue was created. The historical tracking Issue #366 remains closed; no open PRs or Issues were found at the latest repository audit.

### Remaining acceptance
- Real Windows/千牛 validation is still required for 150+ message full-corpus learning and restart recovery, two-device concurrent edits/convergence, multi-shop A→B→A, image/OCR/order evidence linkage, human takeover/auto-reply retry races, real test-order delivery recovery, and Reception Agent image/order/handoff/rollback flows.
- CI and package success prove source/build/test gates only; they do not replace real client acceptance.

## 2026-12-07 续修验收：Knowledge V2 与多店铺长期运行

### 已完成并发布

- `bot-v1.1.6359` 已发布，源码 SHA：`4b231a49d9c7c43a9eee14f61919df1c2a7f9734`。
- 安装包 SHA-256：`3f87baf9555fab8c4238143b815985f9594efd9cd5ab6876d53660aadfcc9da0`。
- 修复 Recall 超限时同答案记录重复执行 ProductScopesOverlap 的性能问题；相同非空答案先短路，不同答案仍保留冲突判断。
- 修订历史与反馈同步游标对负值归零；新增负游标恢复运行测试。
- CloudSync 基线缓存补齐真实记录数/估算字节上限测试，验证 LRU、当前同步店铺保护、忙碌状态延迟淘汰和每店超限拒绝缓存。

### 精确 SHA CI

- Fast Gate：2,564 passed，71 skipped。
- API control plane：211 passed。
- Knowledge V2 bridge integration：74 passed。
- Windows x64 完整构建、WPF 操作验收、运行测试、完整包组装和包校验全部通过。
- 自动回复 8 买家/96 轮、自动发货 8 并发进程/3 轮不确定结果恢复、图片知识生命周期、两设备比较、三设备递归合并及删除复活防护均通过。

### 长期运行指标

- 50,001 条知识重建/检索 P95：3.20 秒。
- SQLite 183 秒持续压力、15,000 次检索，最大 P95 0.09 ms。
- 四店 20,004 条记录并发启动：最大单店 1.66 秒，编排墙钟 2.35 秒，峰值 Working Set 918 MB。
- 九店基线缓存估算约 197 MB；Private Bytes 约 403 MB。
- 全局 CloudSync 基线记录/字节预算、ConversationContextStore 多店软上限、图片附件和消息签名跨店预算均有运行级测试。

### 直答诊断结论

旧版 1.1.6110 日志中的未直答样例分别涉及高风险信息、未批准学习候选和缺少明确上下文的短片段/多候选冲突。当前 1.1.6359 已包含短上下文片段分类及“K歌用”等运行回归；不应为追求直答率而放宽高风险、候选审批、冲突和作用域安全条件。Local-first 模式仍是本地零 AI 直答的必要配置。

### 尚需服务端处理的事项

- 旧版日志中一个店铺的 Bot 客户端令牌返回 401，认领失败；需要核对服务端客户端令牌记录是否存在且启用，不能客户端绕过。
- 旧版分批云同步 HTTP 500 需要服务端 API/数据库日志确认根因。
- 修订同步 HTTP 400 已增加负游标归零保护；升级 1.1.6359 后如仍发生，利用新版响应体诊断继续追查。
- 未执行真实千牛消息发送或服务端部署；真实发送仍必须 dry-run 默认、单次尝试和明确授权。


## 2026-12-08：自动答复取消逐条人工审批

- 目标：Knowledge V2命中答案和AI生成答案均自动完成判断、生成、校验、发送与记录，不等待人工批准。
- 修复：命中风险关键词后继续进入Knowledge V2/AI；非工作时段仍可AI自动答复或发送已配置固定答复；AI上游不可用时使用安全兜底话术。
- 发送前校验：将旧 Manual 动作改为 SafeFallback，保留高风险事实检查；不安全答案自动重答，重答失败时按价格、售后、隐私、时效、设备支持、操作方法等意图生成无虚构事实的兜底答复，再执行校验。
- 指标：旧持久化字段 ValidationManual 暂保留兼容，但展示语义改为“自动安全兜底”，不再代表人工审批。
- 运行边界：不因自动化而编造订单/退款结果，不执行未授权交易操作；人工主动接管/显式Reception Agent工作流独立保留，不作为每条回复的审批步骤。

## 2026-12-09：会话复盘自定义 Bot 后缀作用域补漏

- 发现会话复盘在完成 AI 分析、退出原始 ShopSettingsScope 后，仍统计人工客服回复数量并解析 AI 知识建议；这两项操作会读取当前店铺配置的 Bot 消息后缀，异步线程上可能错误回退到默认 `[AI]`。
- 修复：后处理阶段重新进入本次会话解析出的精确 ShopContext，再统计人工回复和清理 AI 建议中的 Bot 后缀；不会按卖家昵称重新猜测店铺。
- 回归：新增静态检查，确保两项后处理都位于精确 ShopKey 作用域内，并且人工回复计数使用作用域内结果。
- 验收边界：源码与回归测试已提交；CI 和 Windows x64 构建必须以本次提交的精确 SHA 为准，不能沿用此前 SHA 的通过结果。

## 2026-12-09：真实发送确认竞态与 Knowledge V2 反馈缓存回收

- 发送确认修复：`SendDeliveryWatchdog.ConfirmDelivery` 不再把 `Started`（持久化预占）当作物理发送证据；markerless seller echo 必须同时满足 `Started` 与 `PhysicalAttemptStarted`，并在 pending 锁内二次校验。已配置的 Bot 后缀 / 千牛传输标记仍作为独立的明确来源证据，由 Agent timeline fallback 识别，不会把未发送预占终结为成功。
- 人工学习去重：将人工答案比较的原子领取改为 TryAdd/TryUpdate，去重保留期从无必要的 2 小时收敛为 10 分钟，并将该缓存限制为 8,192 条。
- Knowledge V2 反馈缓存：增加每分钟后台清理，聚合缓存 TTL 到期后实际移除；跨店聚合缓存最多 32 个，按 LastAccess LRU 淘汰；买家反馈关联最多保留 2,048 条，并按 5 分钟 TTL 回收。
- 诊断：Knowledge V2 运行缓存指标新增 feedback store / aggregate / pending 计数。
- 回归：新增 markerless reservation-vs-physical-dispatch 静态和 Windows 运行测试；新增反馈缓存 TTL/LRU/pending 清理运行测试；新增人工学习并发去重与容量静态检查。
- 验收边界：必须以本次提交精确 SHA 的 API CI、Windows PowerShell 5.1 Static Gate、Windows x64 build 为准；不执行真实千牛发送或生产部署。

## 2026-12-09：补齐 Agent 后缀作用域与反馈事件分页读取

- Agent timeline 的显式 Bot 后缀 fallback 现在重新进入事件解析出的精确 ShopContext；避免异步回调退出 alias scope 后读取默认后缀，造成多店铺误分类。
- 反馈最近事件 UI 查询改为 SQL LIMIT；180 天聚合使用 512 条 keyset 分页，避免整表物化。
- 云反馈同步按页读取待发送事件与对应 ack；local event digest 使用 SHA-256 增量计算，保持原始规范化顺序和 digest 格式，不再创建完整 180 天列表和拼接字符串。
- 云反馈响应和备份恢复只查询本批次涉及的事件 ID，不再为最多 200 条云端事件加载整张本地反馈表。
- 保留完整备份导出语义；只有用户明确导出完整反馈历史时才返回完整事件集合。

## 2026-12-09：最终回复相关性门禁的自定义后缀作用域

- `ParallelReplyRelevanceGate` 过去用硬编码 `EndsWith("[A]")` 过滤Bot回显，不能识别各店铺独立配置的消息后缀。
- 现在按当前 ShopSettingsScope 或显式 ShopKey 读取该店铺的配置后缀，并同时识别千牛传输标记；店铺作用域无法确认时按安全策略阻止发送。
- 该修复防止配置了自定义后缀的Bot历史消息被当作人工回复，进而误抑制已经成功生成的AI答案。
- 新增静态回归，覆盖精确ShopKey、scope和禁止硬编码旧后缀。

## 2026-12-09：补齐剩余自定义后缀识别与预设答案校验

- 商品链接预设的发送前会话检查此前仍以 `[A]` 排除Bot回显；现改为在精确ShopSettingsScope内使用当前店铺配置后缀。
- Knowledge V2反馈观察器的撤回归因不再硬编码 `[A]`，改用当前事件ShopContext的配置后缀和千牛传输标记。
- 预设答案匹配与来源校验现在按卖家解析精确店铺作用域，再剥离该店铺配置后缀；避免自定义后缀使已知预设答案匹配失败。
- 新增静态回归覆盖这三条链路。

## 2026-12-09：收紧卖家撤回通知的时间归因

- 原时间线撤回逻辑在通知时间缺失时会直接撤回内存中的最后一条客服消息；时间缺失或历史回放时，可能误伤很久以前的回复。
- 现在只允许关联撤回通知前 5 分钟至通知后 3 秒内、且自身具备可信时间戳的客服消息；优先使用精确原生时间戳补足普通时间戳。
- 无可靠通知时间或没有窗口内候选时失败关闭，不再把旧消息标为已撤回。
- 新增静态回归，覆盖缺失时间戳、时间窗口下界/上界和精确时间戳路径。

## 2026-12-09：知识写入与回复来源指纹统一使用店铺自定义后缀

- Knowledge V2 的人工直答保存和Bot答案纠错入口此前只剥离固定 `[A]`，复制带自定义后缀的客服消息可能把后缀写入正式答案。
- Bot回复来源戳、Bot回显去重和历史卡片关联也共用仅识别 `[A]` 的归一化函数；自定义后缀可能造成来源指纹不一致和重复回显记录。
- 现在上述路径按卖家读取店铺配置后缀，并统一剥离配置后缀及独立千牛传输标记。
- 新增静态回归覆盖知识保存、答案纠错和历史来源指纹。

- 来源指纹修复同时将配置后缀读取移出历史候选扫描循环，避免每条历史记录重复读取店铺设置文件。


## 2026-12-09 AI 不可用兜底话术改为店铺配置

- 新增独立的 `AutoReplyRuleConfig.AiUnavailableFallbackText`，在 Windows 客户端「设置 → 回复与通知 → 自动回复规则」编辑并按当前 ShopKey 保存。
- 新店/旧配置缺少字段时默认：`暂时无法获取AI回复，当前由人工进行回复`；显式清空表示禁用 AI 不可用时的自动兜底发送，不会再退回另一条系统硬编码通用话术。
- AI 上游无可用回复、无启用接口或店铺熔断时，先尝试重新验证已批准的 Knowledge V2 离线直答；只有 V2 无可用答案时，才使用当前 ShopKey 配置的兜底话术。
- 原 `HandoffText` 保留给「转人工策略」使用，不再与 AI 不可用兜底混用。答案校验/去重仅保留有明确问题意图的安全回复；未知问题不再套用系统内置的“暂时无法确认具体情况”通用文案。
- 本记录描述源码修改；精确 SHA API CI、Windows x64 构建和真实千牛运行验收以本轮后续结果为准。


## 2026-12-09 — AI 不可用兜底间隔与触发条件收敛

- 在「设置 → 回复与通知 → 自动回复规则」新增「AI不可用兜底发送间隔(分钟)」，默认 5 分钟，0 表示关闭间隔限制，范围 0–1440 分钟。
- 冷却按 ShopKey + 买家身份隔离；只限制店铺配置的 AI 不可用兜底话术，不限制正常 AI 回复、已批准 Knowledge V2 离线直答、转人工固定答复、下单回复或其他买家。
- 文本与图片视觉接待路径共享同一冷却状态。状态写入店铺 state 目录，使用跨进程互斥与原子文件更新；并发发送先取得 reservation，只有发送确认成功或结果不确定时才提交最后发送时间，明确未发送/取消时释放 reservation。进程崩溃留下的 reservation 有过期时间。
- 兜底触发增加有效咨询判断：排除问候、纯确认/感谢、纯标点/数字/表情等非实质消息；保留问句、常见咨询意图和已命中且允许 AI 处理的风险关键词。空白兜底话术仍表示禁用。
- AI 总预算超时与未预期的 AI 管线异常也进入同一受控兜底判定；买家新消息导致的 generation 取消仍立即退出，不发送迟到兜底。
- 本轮加入静态回归保护；仍需 Windows x64 CI 和真实千牛买家链路验收。


## 2026-12-10 — 电视能力答案误拦截与可编辑 AI 回复安全规则

- 真实消息：`本轮真实买家消息`，买家原话「支持电视么？」。旧客户端 `1.1.6661` 在 15:39:03 成功发送首条固定回复「在的，亲！」；之后召回 8 条上下文候选（6 条 `device_support`），AI 生成「电视端有音乐 APP可以使用，具体需确认是否支持绑定您的音乐账号。」。
- 阻塞：15:39:43 发送前校验把「具体需确认是否支持绑定」误读为肯定支持/业务状态；第一次答案被要求重答。重答 AI 请求在 15:40:28 超时，安全澄清兜底也被相同的非断言误判挡住，Generation 最终失败。不是因为买家没有提供商品 ID 导致完全没有知识召回。
- 修复：统一按事实子句拆分肯定断言、对比/并列子句和疑问/核实建议；产品能力门禁、派生事实门禁、知识冲突澄清门禁共享同一非断言识别器。核实建议可进入澄清通道，但不放行未证实的肯定主张。
- 提示词：明确通用设备能力不要求商品 ID；不能从“支持使用”推导“设备有/已安装 APP”或“用户已登录/已绑定”；不同 APP 类型、账号体系、设备型号的相反知识必须分开处理。
- UI：在客户端「转人工策略」新增可编辑 AI 回复安全规则，默认规则可修改并可恢复默认；同一规则用于首次生成和校验/重复回复修复提示。代码级最终事实、隐私和交易安全门禁仍不可被自然语言设置关闭。
- 精确 SHA `d569c51f74d7b4271b275b61329e14ccf30c25d0`：API CI `48502545916` Success；Windows x64 `48502545861` 31/31 Success；正式 Release `48504568669` Success；版本 `bot-v1.1.6663`。
- 真实买家验收仍需用户安装新版本后重新发送「支持电视么？」；CI 通过不代表已在真实千牛环境完成发送。