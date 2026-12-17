# 客户端同步与实时展示的 deep modules 收敛

- **Status**: accepted
- **Context**: 近期热点的行级同步、上传通道、网页实时刷新与消息渲染把同一职责分散在多个浅 module：同步模式与游标提交跨 service/worker/reader/store，上传分级/重试/checkpoint 跨 mirror/planner/两个 queue/adapter，live 轮询在每个视图各写一套，20+ 消息布局与 chat shell 混在一个 1300 行文件中。

## Decision

1. **行级同步 module**：`DatabaseSyncService` 是唯一外部 interface（`Start` / `RequestRescan` / `OnDatabaseFileChanged` / `PendingCount` / `Dispose`），内部拥有调度、mode/priority、同库队列合并、in-flight dirty rerun、SQLCipher 读取、2xx 后游标提交与批次结果解析。`IRowSyncTransport` 是窄 adapter seam，只返回 HTTP 状态与原始 body；`DatabaseRowCursorStore` 与读取器为内部实现。in-flight 期间到来的同库变更不再被丢弃，而是在当前条目完成后按最高优先级重跑。
2. **upload module**：`UploadModule` 拥有 checkpoint 查询/确认、大小分级、批包/分片、同路径去重、重试与临时 tar 生命周期；`FileMirrorService` 仅保留 watcher、扫描与 `DatabaseFileChanged`，通过 `PendingCount` 反压并向 upload module 交付文件；`KeySyncService` 走同一入口且密钥文件固定单文件通道。`IFileUploadTransport` 为窄网络 adapter seam（生产 `HttpUploadClient`，测试内存 adapter）。
3. **live-refresh module**：`createLiveRefresh` 通过 client context 提供共享实例，拥有单一轮询 cadence、visibility 暂停、sessions/最新消息快照、最新消息 merge、selected-session 一致性与“首次错误可见、后台失败静默”的语义；MainPage/ChatView 只消费快照。ChatView 保留分页、搜索、锚点、lightbox、滚动与局部 UI 状态；live 轮询暂停规则归 module。
4. **message rendering module**：`MessageRows` 是纯展示 module，拥有时间分隔、连续消息、居中系统消息、各 `Message` variant 布局与导出复用；live 与导出共用同一 implementation。ChatView 仅保留会话 shell 与交互触发，通过 callbacks 驱动渲染 module。
5. **测试面**：新增 `WeChatSync.Tests`（xUnit，临时 SQLCipher 库、fake sync clock、in-memory row-sync transport）覆盖行级同步与 upload module 接口；前端使用 jsdom + React Testing Library 覆盖 live-refresh module 与 message rendering module。测试通过 module interface，不依赖内部实现细节。
6. **上传阈值配置**：分级阈值统一进入 `SyncConfig`；当前取 `<1MB` 批包（≤8MB / ≤500 文件 / 空闲 5s）、`1MB–4MB` 单体、`>4MB` 分片（2MB/片），并同步更新 ADR-0005 与 README。

## Consequences

- 删除浅 module：`SyncScheduler`、`RowSyncWorker`、`UploadQueue`、`BatchUploadQueue`、`liveMessages` 独立 helper 与重复的内联轮询/消息分支。
- 保留领域契约：`MessageDto` discriminated union、ADR-0008 同构镜像库/库世代与 watermark 合并语义、ADR-0017 的 `MessageReader`/`WechatClient`/FTS 边界不重开。
- 可观察差异仅限已确认项：同库 in-flight 事件由丢弃改为合并后重跑；上传阈值按配置生效（4MB/2MB、8MB/500）；后台轮询失败静默保留快照。
