# 服务器为独立 Kotlin 项目，WeChatSync 仅遵守其契约

服务器（`WeChatSyncServer/`）是独立项目（Kotlin 技术栈），WeChatSync 客户端**不实现、不管理、不打包**服务器。客户端按既有契约对接：`POST /api/sync/files`（octet-stream + `X-*` 头 + sha256 校验）、`POST /api/sync/database-changes`（`databaseRelativePath`+`rows`+`watermarks`）、可选 Bearer、默认 `http://127.0.0.1:5032`（`WECHATSYNC_SERVER_URL`/`WECHATSYNC_SERVER_TOKEN` 可覆盖）。契约以服务器实现为准，出入时客户端适配。

- **Status**: accepted
- **Consequences**: 客户端无法控制服务器落盘细节，依赖其按契约实现；联调验收以两端点行为为准。
