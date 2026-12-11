# Qianniu AI Bot 项目交接上下文

# 2026-12-11 live GitHub verification (supersedes historical release baseline below)

> The 2026-12-10 `bot-v1.1.6663` / `d569c51...` sections below are historical checkpoints, **not** the current latest release. Preserve their historical test evidence rather than relabel it as evidence for a newer binary.

- Verified current `master` head and latest GitHub Release target: `33dff9477a8307f1cae532cb80f51f195fa19d49`.
- Latest published Windows client: `bot-v1.1.6699` (published 2026-12-11 05:52:36 UTC); Release package `qianniu-bot-x64.zip`, size **12,618,850 bytes**, SHA-256 `c0b3e3b312025a0f88946604b554af26c89eb419c440b697e505239ba9a023ba`.
- Exact-head API CI run `48722389532` and Windows x64 build run `48722389515` both completed successfully. Auto-update publication run `48723906729` completed successfully. Previous-head CI failures must not be treated as current-head failures.
- GitHub searches returned **zero open Issues and zero open PRs** at this check. This does not certify operational acceptance or eliminate untracked runtime defects.
- **Outstanding environment-only acceptance**: local Windows installation of this latest published version is **not verified**; validate real Qianniu buyer reception, Knowledge V2 evidence and 150+ message coverage, seller echo / no duplicate send, A→B→A multi-shop reconnect, long-running resource sampling, Reception Agent and test-order recovery. Real-send tests remain dry-run by default and require explicit single-send confirmation.
- **Outstanding process acceptance**: a GPTAuto Reconcile task must be observed through its exact SHA-linked terminal completion lease; successful Observer/Executor workflow runs alone do not prove reconciliation.
- Production deployment is never implied by a GitHub Release; the user must explicitly install through the safeguarded updater. Historical `1.1.6661` buyer logs do not validate `1.1.6699`.


更新时间：2026-12-10  
仓库：`b8vipvip/qnbot`  
默认分支：`master`  
当前正式客户端：`bot-v1.1.6663`  
未完成 Issue：无（Issue #366 已关闭）

## 0. 2026-12-10 authoritative baseline / 当前权威基线

- **当前产品源码 / Release target SHA**：`d569c51f74d7b4271b275b61329e14ccf30c25d0`（本轮后续文档同步为 docs-only，不改变产品 Release target）。
- **最新正式客户端**：`bot-v1.1.6663`；GitHub Release tag `bot-v1.1.6663`。
- **上一正式版本**：`bot-v1.1.6661`；本轮新版本已取代该版本。
- **Windows x64 安装包**：12,603,056 bytes；SHA-256：`fa7820ce9720e8c8f2d440e52479f16cb1a53a6a80f008cb9501ea6a473219ac`。发布资产包含 `qianniu-bot-x64.zip`、`update.json`、`qianniu-bot-rescue-update.ps1`。
- **同一精确 SHA 的完整交付门禁**：API control plane CI run `48502545916` Success；Windows x64 release build run `48502545861` Success（31/31）；正式发布 run `48504568669` Success。三个工作流均绑定 `d569c51f74d7b4271b275b61329e14ccf30c25d0`。
- **API CI**：Fast Gate **2,670 passed / 71 skipped**；Windows Static Gate、Full Gate / Build Package **15/15**；control plane tests 和 Knowledge V2 bridge integration regressions 均通过。
- **Windows x64**：Release/x64 编译、ShopKey/会话学习、图片证据/条件式建议、Windows 生命周期、自动回复多买家并发、自动发货跨进程恢复、图片知识生命周期、WPF 知识中心、Knowledge V2 事实/作用域、SQLite 崩溃恢复和完整运行包校验/上传全部通过。
- **本轮事实校验修复**：把肯定事实主张与疑问/核实建议拆分；`具体需确认是否支持绑定`、`我再确认是否支持`、`具体要看设备型号`不再被当成正面能力或已发生业务状态。商品/设备通用能力问题不因缺少商品 ID 自动拒答；无商品 ID 的已批准证据仍须匹配同一设备/功能范围。未证实的 APP 存在/安装、用户已登录/已绑定、订单/价格/退款/库存动态状态仍需独立证据。
- **最终安全门禁**：只有核实建议时可以进入冲突澄清通道；如果答案仍含肯定支持主张且冲突未解决，继续阻止直接发送。AI 重答和重复答案修复也使用相同的店铺安全规则。
- **客户端设置**：在「转人工策略」新增可编辑的「AI回复安全规则」多行文本框和「恢复默认安全规则」按钮；规则文本进入首次 AI 生成及校验重答/重复答案重生成提示。最终事实校验、敏感信息保护和未授权交易限制由独立代码门禁执行，不能靠编辑文本关闭。
- **SQLite / 长期压力**：50,001 条知识完整语料；181.2 秒持续检索 10,250 次，最大 P95 0.54 ms；堆增量约 0.41 MB，Private Bytes 减少约 48.1 MB，句柄减少 11。
- **多店压力验收**：4 店、20,004 条记录隔离进程压力通过；编排墙钟约 4.01 秒，最大单店约 2.62 秒，峰值 Working Set 约 828 MB，Private Bytes 约 769 MB。
- **真实环境验收仍待执行**：将真实 Windows/千牛客户端更新至 `bot-v1.1.6663`，重新测试消息 ID `本轮真实买家消息`、买家原话「支持电视么？」；确认候选、AI 生成、最终校验、发送队列和卖家回显完整闭环。此前 15:38:55 的日志来自旧客户端 `1.1.6661`，不能视为新版本真实发送验收。
- **安装/部署边界**：正式客户端已发布，但没有对用户本地 Windows 客户端执行安装，也没有执行服务器部署或真实千牛消息发送。用户需在客户端「设置 → 关于与更新」检查并明确确认安装；更新器会校验 SHA-256、备份程序与用户数据，启动失败时回滚。
- **仓库状态**：最新 GitHub API 检查无开放 PR、无开放 Issue。本轮直接在 `master` 修复，没有新建分支或 Issue。

## 1. 当前目标

继续以当前 master 源码、精确 SHA 的 GitHub Actions 和最新正式客户端的真实运行证据为准，优先保证：

1. 买家消息接收、buyer/seller/ShopKey 身份和 Bot Web 消息镜像；
2. 多店铺 CDP 会话隔离、重连和长期资源生命周期；
3. Knowledge V2 完整会话、全语料覆盖、检查点恢复和安全候选；
4. 通用接待流程 Agent 的自主发布、证据闭环、运行时执行和回滚；
5. GPTAuto Reconcile / Release 工作流精确 SHA 关联。

不得将源码实现、CI 通过、Release 发布和 Windows/千牛实机验收混为同一个完成状态。

## 2. Repository instructions and safety

- 修改前先读 `.github/GPTAUTO_SMART_UPDATE.md`、本交接文档、`docs/QIANNIU_CHAT_AUTOMATION_PROGRESS.md`；涉及发送链时再读 `docs/QIANNIU_SEND_RELIABILITY_INCIDENTS.md`。
- 生产消息接收仍以注入脚本、WebSocket 41010、CDP/QN 事件为主；UIA v2 / IMSDK 研究工具不得未经真实验证接入主链。
- 不使用固定 AliRender PID；通过命令行中的 `--render_id=bench_im` 识别 renderer。
- 真实发送测试默认 dry-run，必须显式确认，只能一次发送且不得自动重试。
- 不提交真实客户名称、账号标识、聊天正文、截图、订单/SKU 或令牌。
- 用户的 PowerShell/PSReadLine 不适合粘贴长多行命令；优先提交脚本并提供短命令。
- 所有高风险付款、账户、退款、履约和隐私动作必须 fail-closed。

## 3. Current release baseline

- Latest stable release：`bot-v1.1.6663`。
- Product source / Release target：`d569c51f74d7b4271b275b61329e14ccf30c25d0`。
- Previous stable release：`bot-v1.1.6661`。
- Windows x64 package size：12,603,056 bytes；SHA-256：`fa7820ce9720e8c8f2d440e52479f16cb1a53a6a80f008cb9501ea6a473219ac`。
- Exact-SHA API CI run `48502545916`、Windows x64 build run `48502545861`、auto-update release run `48504568669` 全部成功；均绑定上述同一产品 SHA。
- 发布资产：`qianniu-bot-x64.zip`、`update.json`、`qianniu-bot-rescue-update.ps1`；发布流水线已验证资产存在并校验包哈希。
- 本次发布包含非断言式核实语句识别、设备能力证据适用范围、冲突澄清门禁一致性、AI回复安全规则可编辑配置，以及首次生成/重答提示统一。
- 50,001 条 SQLite / 180 秒压力、4 店 20,004 条记录隔离压力、完整 x64 包组装/校验/发布均通过。
- 真实千牛买家消息的重新发送验收仍待用户安装 `bot-v1.1.6663` 后执行；CI/Release 成功不代表用户本地已安装或真实消息链已验证。
- 后续 master 上的产品源码修复必须通过精确 SHA CI/Windows build；Release target 之前的客户端不会自动包含后续提交。
- 生产安装仍需要管理员/用户明确操作；CI 和 GitHub Release 不得替代用户确认安装或服务器部署。

## 4. Repository status

- 2026-12-10 GitHub API 检查：当前没有开放 PR；当前没有开放 Issue。
- 本轮直接在 `master` 提交产品修复及回归测试，没有新建分支或 Issue。
- 当前正式客户端为 `bot-v1.1.6663`，产品 Release target 为 `d569c51f74d7b4271b275b61329e14ccf30c25d0`。
- 本轮代码、精确 SHA CI、Windows x64 构建和正式 Release 已完成；真实千牛买家会话、电视端支持问题复测及候选过滤日志分析仍属于环境验收，不能标记为已完成。
- 真实千牛订单、双设备和多店 A→B→A 属于环境验收，必须使用独立真实运行证据确认，不以 CI 结果替代。

## 4.1 Historical branch and closed-PR audit — 2026-12-06

- Repository snapshot: 302 branch refs including `master` (301 non-master refs), 540 closed PRs, 0 open PRs, 0 open Issues. The current `master` is the only active integration target.
- Closed-but-unmerged PRs were reviewed individually; do not merge their stale branch tips wholesale:
  - #532 was explicitly superseded by #533; #510 by #511.
  - #445's OCR routing, authoritative ShopKey scope, redacted OCR task details, admin detail/export UI and regressions are present on current master; its closure comments explicitly confirm the replacement.
  - #345's confirmed Bot echo fallback and human-takeover / evidence-wait guards are covered by current master code and `tests/test_20261029_bot_reception_recovery_static.py`; the mirror-ingress follow-up is merged as #350.
  - #225 was superseded by #287; #158 by #160; #249 by #248.
  - #325 is an obsolete GPTAuto v0.15.7 sync snapshot; current master contains later canonical GPTAuto sync/runtime.
  - #112's old returning-buyer bridge is superseded by the current first-inquiry reservation/runtime implementation and its current regression tests.
  - #2 and #6 are exploratory/read-only IMSDK discovery work, not production product changes; they are not safe to merge into the product runtime.
- Forty-six non-master branch refs have no PR head association. They were sampled by commit and compared against master:
  - Historical GPTAuto version/token/quoting aliases point to old snapshots or duplicate SHAs and are superseded by current GPTAuto integration.
  - Shared image Web import and visual-understanding rules are already represented in master via merged image-sync PRs #465–#467 and current `VisualUnderstandingRuleService` plus tests.
  - The old `KnowledgeMemoryEngine` direct-delay branch targets a retired engine; current runtime uses Knowledge V2.
  - The first-inquiry shadow-reservation fix is present in current runtime/tests.
  - The mobile Knowledge V2 smart-import branch adds only server-side queue endpoints; current master has no matching Windows Bot consumer/poller. Do not merge a stranded API queue without completing the client protocol and UI.
  - The configured-account OCR branch adds account phone/mobile fields to API output. Do not merge this PII expansion without a separately reviewed necessity, authorization, minimization and redaction contract.
  - The old guarded-recharge branch is tied to closed Issue #70 and high-risk account/payment operations. Keep all such operations fail-closed; do not merge the stale branch tip into the product runtime.
  - Mobile safe-diagnostics, ShopKey cloud sync, and release-shadowed reservation protections are already represented by current master code/tests.
- No safe, unique, production-ready branch delta was identified that should be merged into current master. Keep historical refs as audit evidence; do not create replacement branches or Issues. The available GitHub integration is read-only for branch refs, so branch deletion is not part of this audit.
- Future fixes must be committed directly to `master`, covered by regression tests, and validated with exact-SHA API CI and Windows x64 build before release.

## 5. Architecture

- Windows WPF Bot：`src/Bot/`
- Qianniu WebSocket/CDP/QN and send chain：`src/Bot/ChromeNs/`
- Knowledge Center V2：`src/Bot/Knowledge/`
- Shop identity and control-plane scope：`src/Bot/ShopScope/`
- Ubuntu FastAPI control plane：`services/api-control-plane/`
- Discovery lab：`tools/qn_discovery_lab/`
- Windows diagnostics：`scripts/`
- Regression contracts：`tests/`

生产接收主链：

```text
Qianniu renderer
  → injected script / local WebSocket 41010
  → physical CDP session + ShopKey authority
  → buyer/seller conversation identity
  → message dedupe / burst coalescing / generation
  → Knowledge V2 / AI
  → Bot-owned draft + active conversation guard
  → verified submission + seller echo / delivery evidence
```

## 6. Current implementation state

- Multi-shop runtime coordinator uses exact ShopKey / CDP SessionId / TargetId and focused WebView proof.
- Generation watchdog, bounded CDP execute gate, active buyer confirmation deadline and reliable-send evidence checks are in the production source.
- Knowledge V2 session learning uses five-minute inactivity, complete paginated history, full-corpus batches, durable checkpoints, source/transcript fingerprints and per-ShopKey circuit breakers.
- Verified human-evidence auto-add is integrated in `master`: AI-generated FAQ and conditional outcomes are grounded in exact buyer + non-Bot human-reply evidence, published through atomic Knowledge V2 transactions, and covered by dedicated regression tests. The historical `feat/knowledge-v2-human-evidence-auto-add` branch is no longer a required merge source. Exact-SHA API CI and Windows x64 build for `a1877bf04d4574158567e53bd30d26918e74a1bc` passed, and stable release `bot-v1.1.6102` was published from that exact SHA.
- BuyerIdentityAliasService now has a bounded 5,000-entry trigger / 4,000-entry LRU target with coalesced cleanup and conditional key/value removal.
- QN inbound buyer messages and seller echoes validate the seller endpoint/login nickname and stable TargetId when available; ConversationContextStore rejects timeline writes outside the exact ambient ShopKey scope.
- PRs #426/#429/#430/#431 are already merged into master and included in the 1.1.2379 lineage; 1.1.2380 adds the ShopKey catalog refresh/settings fix.
- GPTAuto Release discovery, exact source SHA build selection and dynamic display_title correlation are corrected in master; historical task #434 is now DONE with a RELEASED Completion Lease and exact Merge SHA receipt.

## 7. Next acceptance work

### P0 — message channel and mirror (#307)
- Confirm latest supported Qianniu client receives buyer identity + message body.
- Verify Bot Web history persists after initial sync and buyer switching never cross-renders old messages.
- Verify reconnect, restart, multi-window and multiple account behavior.
- Inspect AliRender bench_im, CDP target, IMSDK typeof probes and local 41010 ownership.

### P1 — multi-shop and long-running stability (#426/#429/#430/#341)
- A→B→A shop switching, same seller nickname across shops, stale frames and reconnect.
- Private profile v1→v2 migration, backup/restore and cross-process edits.
- Neutral defaults for new shops; old-shop strategy preserved; dangerous actions disabled.
- Duplicate standby channels, event subscription count, process memory/handles/threads under sustained operation.

### P1 — Knowledge V2 full learning (#339/#431)
- 150+ turns, complete timeline, all current V2 records covered in batches.
- Restart checkpoint resume, source revision drift, upstream 502/503 and scheduler invariant circuit recovery.
- Human evidence IDs must map to the exact current transcript.
- Current master includes the narrow evidence-gated AI-generated FAQ auto-publish path without per-item human approval or mandatory gray rollout. It is limited to complete exact buyer + non-Bot human-reply evidence, verified low-risk corpus writes, exact ShopKey isolation, PII/risk/dedup/version gates, atomic transaction, rollback history and immediate index refresh. Unverified generic suggestions and reply-style profiles remain dry-run; high-risk business actions remain fail-closed.

### P1 — Reception Agent autonomous workflow publication (#346)
- PR #442 changed the workflow catalog from draft-only to a ShopKey-scoped active catalog; validated Agent publications take effect immediately without administrator approval or mandatory gray rollout.
- PR #443 requires the exact ShopKey from the Knowledge Center/event, verifies seller↔ShopKey identity, and pins active, legacy and history paths to one resolved ShopContext. Publish/rollback use cross-process locking, revision CAS, monotonic per-flow versions, immutable history and legacy migration.
- The current branch adds AI workflow generation to session learning, alias-bound buyer/human-reply/visual/order evidence, immediate active-catalog publication, runtime-index invalidation/revision refresh, and a durable per-shop state machine integrated with canonical text and vision reply pipelines.
- Runtime state is restored after restart; stale versions/expired cursors are repaired; uncertain sends are not retried; repeated deterministic faults trigger revision-CAS rollback. HANDOFF requires a configured shop notification channel. READ_ONLY_TOOL remains fail-closed and is not auto-generated.
- Payment, recharge, refund, account mutation and actual fulfillment remain outside catalog authority and require separate authoritative evidence and idempotent execution guards.
- Remaining acceptance is real Windows/Qianniu execution: same-nickname multi-shop isolation, A→B→A, restart, long-running sessions, image/OCR progression, notification delivery, and end-to-end test-buyer workflows. CI/build success is not field acceptance.

### P1 — GPTAuto Reconcile regression maintenance
- Keep exact source SHA, Windows build association, task-aware run title and terminal Completion Lease checks covered by regression tests.
- Do not treat Observer/Executor success or a dispatch marker as terminal completion.
- Historical PR #434 is closed with terminal DONE evidence; future tasks must retain the same exact-SHA receipt discipline.

### P1 — order automation crash recovery
- Verify auto-reply and virtual-goods auto-delivery recovery on real test orders.
- Confirm restart recovery never repeats a consumed confirmation click or uncertain send.
- Verify persistent manual-review escalation and operator-visible recovery status.

## 8. Windows read-only diagnostics

Run from repository root:

```powershell
powershell.exe -NoProfile -File scripts\Invoke-QnBotAcceptanceDiagnostics.ps1
```

The script reports OS/.NET version, Bot/Qianniu process counts and resource metrics, bench_im renderer presence, local 41010 ownership/reachability, and a loopback-only read-only CDP probe for `window.imsdk`, `invoke`, and `on` when the target can be identified unambiguously.

It writes JSON and Markdown under `%LOCALAPPDATA%\QianniuAiBot\diagnostics\`. It does not collect chat text, account nicknames, cookies, tokens, target URLs, raw command lines, raw logs or screenshots; it does not send messages, modify settings, stop processes or upload reports.

Optional existing samplers:
- `scripts/Collect-QnBotMemory.ps1`: process/system memory, CPU, handles and threads.
- `scripts/Collect-QnBotGcTrace.ps1`: bounded CLR GC ETW; the ETL may contain events from other .NET apps and must be reviewed before sharing.

## 9. Acceptance and issue management

- Issue #366 is closed; current open Issue count is 0 and open PR count is 0.
- Do not create new ordinary issues or branches; continue direct source fixes on `master` and keep the handoff/progress documents current. Do not reopen #366 solely to track already-verified code work.
- Every source fix gets regression coverage.
- Every Windows script must pass the Windows PowerShell 5.1 parser.
- Exact-SHA CI and x64 build are required before release.
- Real runtime behavior still requires real Windows/Qianniu evidence.
- Keep high-risk business operations fail-closed until their independent evidence and idempotency gates pass. Reception workflow definition publication itself is autonomous and does not require administrator approval.


## 2026-12-07 续修记录：Knowledge V2、多店铺压力与云同步恢复

### 已验证产品修复与正式版本

- 正式版本：`bot-v1.1.6359`。
- Release 源码 SHA：`4b231a49d9c7c43a9eee14f61919df1c2a7f9734`。
- x64 安装包 SHA-256：`3f87baf9555fab8c4238143b815985f9594efd9cd5ab6876d53660aadfcc9da0`。
- 安装包大小：12,512,226 bytes。
- Release：bot-v1.1.6359（正式稳定版本）
- 未执行服务器部署或真实千牛消息发送；本轮完成的是源码、Windows x64、API 和运行回归验收。

### 本轮修复

1. Knowledge V2 候选超限冲突判断：相同且非空的答案先做精确比较，避免对数千条重复答案反复执行商品范围归一化；不同答案仍保留原有冲突判定。
2. 修订历史与反馈云同步游标：本地持久化负游标统一归零，避免服务端因负游标返回 HTTP 400；修订同步增加负游标恢复运行测试。
3. 云同步基线缓存：补充真实基线条目压力测试，覆盖全局记录数、估算字节上限、LRU 淘汰、当前同步店铺保护和每店超限拒绝缓存。
4. 保留并验证短上下文片段分类（如“K歌用”）的上下文依赖判断；不放宽高风险、未批准候选、冲突和未解析作用域的直答安全门禁。

### 精确 SHA 验收结果

- Fast Gate：2,564 passed，71 skipped。
- API control plane：211 passed。
- Knowledge V2 bridge integration：74 passed。
- Windows PowerShell Static Gate：通过。
- Windows x64 build、完整包组装、包内容检查、上传和 SHA-256 校验：通过。
- 自动回复：8 买家 × 12 轮，96 条并发接待回归通过。
- 自动发货：8 个并发进程、3 轮不确定结果崩溃/重启恢复通过。
- 图片知识：OCR 重试、原图附件、消息撤回、V2 撤销、云端墓碑及显式恢复通过。
- Knowledge V2：事实/作用域、两设备比较、三设备递归原子合并、删除墓碑和复活防护通过。
- WPF 知识中心操作验收通过。

### 长期运行指标

- 50,001 条知识冷加载、重建与检索 P95：约 3.20 秒。
- SQLite 连续压力：183 秒、15,000 次检索、最大 P95 约 0.09 ms；堆增量约 0.5 MB，Private Bytes 减少约 19.8 MB。
- 四店并发：20,004 条记录；最大单店启动约 1.66 秒；四店编排墙钟约 2.35 秒；峰值 Working Set 约 918 MB。
- 九店云同步基线估算约 197 MB；Private Bytes 约 403 MB。
- CloudSync 全局基线记录数/估算字节预算、LRU、忙碌同步状态延迟回收均有运行级回归覆盖。
- ConversationContextStore 的 72 小时保护窗口、256 条软上限和长期闲置回收已有多店运行测试；图片附件与消息签名缓存有跨店全局预算测试。

### 旧版运行日志中的外部阻塞

- 12 月 7 日上传的旧版 1.1.6110 日志中，有一个店铺的服务端 Bot 客户端令牌返回 401，恢复/认领失败。客户端必须继续 fail-closed；需要在服务端 Bot 客户端管理中核对该店铺令牌记录是否存在且启用，不能通过放宽授权绕过。
- 同一批旧日志还出现分批同步 HTTP 500。当前客户端保留了受限的响应体诊断；要确认 500 根因仍需服务端 API/数据库异常日志，不能仅凭客户端 HTTP 状态猜测。
- 旧版修订同步 HTTP 400 已增加负游标归零保护；若 1.1.6359 后仍发生，使用新版响应体诊断继续定位。

### 当前仓库状态与后续边界

- 默认分支：`master`；本轮直接在 master 修复。
- 当前无开放 PR、无开放 Issue；未新建分支或 Issue。
- 代码级 CI 与运行回归通过后，不再仅因缺少真实店铺环境而把已通过的代码修复登记为未完成。
- 仍需区分代码验收与外部环境：服务端 401 令牌记录需管理员修复；HTTP 500 需服务端日志；真实千牛发送验证必须继续遵守 dry-run 默认、单次发送和明确授权规则。


## 2026-12-08 自动答复闭环决策与修复

- 用户明确要求：买家正常咨询、Knowledge V2直答和AI生成答案都不得逐条等待人工授权/审批；人工不再承担日常答案审核。
- 已定位的旧阻断：自动回复关键词规则对“强制转人工/仅人工确认”直接返回 AllowAutoReply=false；MyOpenAI 与 StreamingBuyerAnswerPipeline 因此停止回答。发送前 PreSendAnswerValidator 对高风险或二次校验失败返回 Manual，ReplyDeduplicationService 直接阻止发送。
- 修复方向：关键词规则改为AI自动处理/敏感信息保护；AI正常走Knowledge V2上下文和常规生成；上游失败使用自动安全兜底。发送前校验保留事实、数字、订单状态、知识冲突和交易承诺检查，但不再要求人工审批；重答失败后生成按意图分类的安全答复并再次校验。
- 保留的边界：不伪造价格、退款、赔偿、物流或订单状态；不索取密码、验证码、完整身份证/银行卡号；实际订单/充值/退款操作仍需有真实业务接口授权和成功回执。显式Reception Agent接管、真实人工主动接管仍是独立工作流，不作为日常答案审批门槛。
- UI 与服务端规则描述同步改为“风险关键词自动处理”“敏感信息保护”“提醒不阻断自动答复”。KnowledgeV2AuthorityPolicy.IsProductionApproved 是知识记录的运行资格校验，不代表每条答案需要人工审批。

## 2026-12-09 续修：发送确认来源与反馈缓存边界

- markerless seller echo 只能确认已经越过物理发送 fence 的 pending；单纯的持久化 reservation 不再构成发送成功证据。显式配置后缀 / 千牛传输标记仍用于识别 Bot authored timeline。
- Knowledge V2 反馈聚合缓存有 1 分钟 TTL、32 店全局 LRU 与定时物理回收；Pending feedback correlation 有 5 分钟 TTL 和 2,048 条硬上限。
- 人工答案比较去重为原子领取，10 分钟去重窗口，最大 8,192 条；避免高并发重复学习任务与长期残留。
- 上述修改仍需精确 SHA CI + Windows x64 通过后才视为代码验收；不代表真实千牛发送或生产部署已执行。

## 2026-12-09 续审：多店铺后缀作用域与反馈历史内存边界

- Agent timeline 在 delivery ledger 不匹配时检查配置后缀，必须使用本次事件的 ShopContext；不允许退出 scope 后读默认配置。
- FeedbackService 的近期历史、180 天聚合、云同步 digest 和云端 ID 对账已改为 SQL keyset pages / incremental SHA-256 / batch ID lookup。
- 反馈聚合缓存仍限制 32 店、1 分钟 TTL；反馈 Pending 限制 2,048 条；人工比较去重限制 8,192 条。
- 完整反馈备份导出保留全量语义，不把运维导出误改成只导出最近页。


## 2026-12-09 — Shop-scoped AI-unavailable fallback

- Added a dedicated `AiUnavailableFallbackText` field to the per-ShopKey `AutoReplyRuleConfig`, editable under Windows Settings → Reply & Notifications → Auto Reply Rules.
- New and legacy configurations default to `暂时无法获取AI回复，当前由人工进行回复`. An explicitly empty value disables the automatic outage message; the runtime does not substitute another hard-coded generic response.
- On missing/failed AI endpoints or an open shop circuit, a currently approved Knowledge V2 offline direct answer is revalidated first. Only when that answer is unavailable does the pipeline use the current ShopKey's configured fallback.
- The existing `HandoffText` remains a transfer-policy field and is not reused for AI outage handling. Unknown-question answer-validation fallback no longer embeds the generic “暂时无法确认具体情况” message; topic-specific validated fallback answers remain.
- Source changes still require exact-SHA API CI and Windows x64 validation before release.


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