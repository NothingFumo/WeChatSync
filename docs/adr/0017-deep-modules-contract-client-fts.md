# 消息语义、DTO 契约、前端请求与 FTS 写入的 module 收敛

- **Status**: accepted
- **Context**: 网页端近期热点集中在消息渲染与契约、消息读路径、前端请求与 FTS 写入；这些位置的接口和实现存在重复分类、重复读路径、手写字段清单与跨 seam 泄漏。

## Decision

- **消息语义（discriminated union）**：服务端 `MessageDto` 是以 `kind` 判别的 sealed variant；`revoke` 是独立 variant。客户端只消费服务端给出的 `content`（用户可见/可复制文本）与 variant 专属字段，不解析原始微信 XML，不推导 `kind`。原始 XML 仅存在于服务端解析层。
- **消息读取 module**：`MessageReader` 对分页与 FTS 搜索只暴露一个 `page(wxid, MessageQuery)` operation；HTTP 层保留 `/messages` 与 `/search` 两个 adapter。候选分片定位、`rowToMessage`、归档原文关联由同一 implementation 拥有；`ReplicaReadContext` 提供请求级 `contactMeta` / `myRowId` / 分片定位缓存，不跨请求缓存。
- **DTO 契约生成**：Kotlin serializer 描述符是唯一 wire 契约源。Gradle `generateWebContract` 生成 `web/src/lib/generated/contract.ts` 与 `contract.json`；`verifyWebContract` 校验漂移并作为 `test` 依赖。前端直接导入生成的 wire 类型，`types.ts` 只保留 UI 专用类型。
- **前端请求 module**：`web/src/lib/client.ts` 拥有全部 `/api/web` 路径、查询参数、媒体引用解析与朋友圈媒体下载/解密；视图通过 `WechatClientContext` 注入 client。生产使用 `FetchTransport`，预览与测试注入 fake adapter，不再覆写全局 `window.fetch`。
- **FTS 写入 handler**：FTS 库的所有表由 semantic handler seam 上的 `handleFtsRow` 处理：内容影子表写 FTS5 虚拟表，普通 FTS 表保留客户端 rowid 并使用 `INSERT OR REPLACE`，`_session_delete_info` 删除文档；通用 `writeRow` 不感知 `isFts`。
- **FTS 失败语义**：FTS 派生索引失败不阻塞主数据同步。`POST /api/sync/database-changes` 仍返回 HTTP 200、`applied` 与 `watermarks`，并携带结构化 `indexErrors`；失败行进入 FTS 库的 `_wcs_fts_retry` 重试队列，`_sync_meta` 写入 `fts:dirty=1`。下一次该 FTS 库无新错误的同步批次结束后，服务端启动时也会尝试重建；全部成功才清除 dirty 标记。

## Consequences

- 原始 XML 不再跨越服务端 seam；消息类型新增只需改服务端解析/variant 与重新生成契约。
- 前端 rendering 分支对 `kind` 可穷尽；请求路径与媒体地址只在一个 module 内维护。
- 同步协议向后兼容：新增 `indexErrors` 字段由既有客户端忽略；FTS 失败可观测且可恢复。
- 生成物入库；改 DTO 后必须运行 `gradlew generateWebContract`，否则 `test`/`verifyWebContract` 失败。
