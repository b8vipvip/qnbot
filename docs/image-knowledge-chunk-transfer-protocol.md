# 图片知识分块传输协议（Issue #698）

## 目标与兼容策略

本协议在现有 metadata-only 增量同步（PR #699）之上增加二进制分块传输。旧 JSON/Base64 sync 保留为能力协商回退路径；新客户端只有在服务端明确返回 chunk protocol capability 后才切换。

## 身份与隔离

所有会话均绑定 `client_id + shop_key + seller + image_id + sha256 + total_bytes`。每次创建、查询、写入、完成、取消和下载请求都重新校验 runtime client 与 `X-Shop-Key`，并调用现有 `_require_image_shop_scope`。禁止仅凭 session id 授权。

## 上传状态机

`created -> receiving -> verified -> committed`；失败可重试，过期或主动取消进入 `expired/cancelled`。会话持久化在 SQLite，chunk 临时内容存储在服务端私有临时目录，目录按 client/shop/session 分层并通过服务端映射，不使用用户输入拼接路径。

### 创建

`POST /api/runtime/v1/bot-web/image-knowledge/uploads`

请求字段：`shop_key,seller,image_id,image_sha256,total_bytes,mime_type,image_name,chunk_size,base_revision`。

服务端校验 1..8MiB、SHA-256 格式、MIME 白名单、ShopKey scope。相同 scope + image_id + digest + total_bytes 的活跃会话返回原 session 和已接收 offset；不同 digest 创建新会话。

### 写入分块

`PUT /api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}`

二进制 body，要求 `Content-Range: bytes start-end/total` 与 `X-Chunk-SHA256`。当前版本采用固定 chunk_size，除最后一块外必须完整对齐。重复 offset 且 chunk hash 相同返回幂等成功；相同 offset 不同 hash、重叠区间、缺失前置块、越界均拒绝。每块写入前先落临时文件，再以 SQLite 事务登记 offset/hash/length。

### 完成

`POST /api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}/complete`

服务端确认 offset 连续覆盖 [0,total_bytes)，流式计算完整 SHA-256，验证 MIME magic bytes，再调用现有同步的 CAS/revision 规则提交 BLOB。提交与 session 状态变更需可恢复：完成后重复请求返回同一 revision，不重复创建 revision。未满足 base_revision 时返回冲突，不覆盖云端新版本。

## 下载

`GET /api/runtime/v1/bot-web/image-knowledge/{image_id}/content`

支持标准 `Range: bytes=start-end`，返回 206、Content-Range、Accept-Ranges、ETag（SHA-256）。无效范围返回 416。下载始终限定 client/shop/seller/image_id。客户端写入本地 .part 文件，持久化已校验 offset；重启后以 Range 继续，完成后整体 SHA-256 校验并原子替换。

## 清理与运维

- 后台定期清理超过 24 小时未活动的 upload session 及临时块。
- 数据库只保存会话元数据、offset、chunk hash，不将整个文件反复复制进 SQLite。
- 限制每 client/shop 并发会话数、总临时磁盘占用和请求速率。
- 日志仅记录 session 短 ID、ShopKey 脱敏标识、offset、长度、耗时与结果，不记录图片内容或凭据。

## 必须覆盖的测试

1. 分块顺序上传、乱序/缺块拒绝、最后一块短块。
2. 同 offset 同 hash 幂等；同 offset 不同 hash 冲突。
3. 重叠、越界、错误 Content-Range、chunk hash 错误。
4. 完整 SHA 错误、MIME magic bytes 不匹配、完成重复提交幂等。
5. base_revision 冲突不覆盖云端新 revision。
6. client_id / ShopKey / seller / image_id 任一不匹配均拒绝。
7. 服务端重启后 session 和已确认 offset 恢复；临时文件丢失时安全要求重传。
8. Range 206、416、断点续传、ETag 变化、完整 hash 验证。
9. 过期清理不删除活跃会话，不触碰正式图片 BLOB。
10. 旧客户端仍可走 JSON/Base64，未协商前不得切换协议。

## 分阶段交付

- A：服务端 session schema、创建/状态/分块/完成/取消接口与 API 测试。
- B：Range 下载及权限、完整性测试。
- C：Windows 客户端 upload outbox、下载 .part、offset 持久化及重启恢复。
- D：能力协商、灰度切换、旧协议回退、双店铺 Windows 实机验收。
