# 图片知识分块上传与 Range 下载（服务端首阶段）

本实现为现有图片知识 revision / tombstone / ShopKey 授权链路增加可恢复传输层；不改变图片记录 ID、SHA-256 去重、CAS revision 和现有 JSON 同步兼容接口。

## 上传流程

1. 使用 runtime client 凭据及 `X-Shop-Key` 调用 `POST /api/runtime/v1/bot-web/image-knowledge/uploads`。
2. 请求体提交 `shop_key`、`seller`、`image_id`、`image_sha256`、`total_bytes`、`mime_type`、元数据、`base_revision` 和店铺同步游标 `since_revision`。
3. 服务端校验 ShopKey → runtime client → seller 授权关系，创建 24 小时上传会话。
4. 按 1 MiB 分块调用 `PUT /api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}/chunk?offset=N`。请求体为原始二进制；必须提供 `X-Shop-Key` 和 `X-Chunk-SHA256`。
5. 同一 offset、长度和 SHA-256 完全相同的重试幂等；不同内容冲突；不允许越界或重叠。
6. 调用 `POST /api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}/complete`。服务端要求 offset 连续、总字节数精确、每块 SHA-256 正确、整图 SHA-256 正确，再调用现有图片同步事务完成 MIME/图片格式验证、ShopKey/Seller 检查和 revision CAS。
7. 完成结果保存在 session 中，重复 complete 返回同一结果。失败的 finalizing 会话可重试 complete，不会重新上传已保存分块。

## 恢复与管理

- `GET /uploads/{upload_id}` 返回连续前缀 `next_offset`、接收字节数和会话状态。
- `DELETE /uploads/{upload_id}` 取消未完成会话。
- 过期会话及其分块通过外键级联清理；TTL 为 24 小时。
- 所有会话、分块均以 `client_id + shop_key + upload_id` 作为隔离边界。

## Range 下载

`GET /api/runtime/v1/bot-web/image-knowledge/{image_id}/blob?seller=...` 支持标准 `Range: bytes=start-end` 和 suffix range，返回 206、Content-Range、Accept-Ranges、ETag 与 X-Image-SHA256。省略 Range 时返回完整二进制；无效/越界 Range 返回 416。

## Windows 客户端接入

- 上传：1 MiB 二进制分块，SQLite 持久化 upload_id 与 SHA-256，按服务端 next_offset 续传。
- 下载：同步请求声明 `prefer_range_download=true`；服务端在增量和冲突响应中省略 Base64，客户端按 1 MiB HTTP Range 请求下载。
- 下载临时文件写入当前 ShopKey 的图片目录，文件长度作为恢复 offset；客户端重启后从已落盘长度继续请求。
- 下载完成后核对 Content-Range、响应整图 SHA-256、实际文件 SHA-256，随后注入兼容层 `image_base64` 并复用原子图片应用流程；成功后清理临时文件。
- 不支持 Range 协商的旧服务端仍按旧 JSON/Base64 响应，保持升级兼容。

## 约束与未完成项

- 单张图片仍限制为 8 MiB；分块大小 1 MiB。
- CI 静态测试不能替代真实 Windows 客户端网络中断、客户端重启、服务端重启和双店铺隔离实机验收。
- API runtime 回归已覆盖完整下载、普通/后缀/截断 Range、无效与不可满足 Range、重复 Range 幂等响应及 ShopId 店铺授权边界；仍需 Windows 实机断点恢复、网络中断和服务端重启验收。
