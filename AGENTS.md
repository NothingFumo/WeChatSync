# WeChatSync 项目导航
只列入口;规则正文以各文档为准。
## 消息渲染、DTO 与前端请求
- 消息样式、卡片与截屏对照规则:先读 `docs/adr/0016-wechat-native-rendering.md`;架构收敛决策见 `docs/adr/0017-deep-modules-contract-client-fts.md`。
- 消息语义唯一出口:服务端 `WeChatSyncServer/src/main/kotlin/com/wechatsync/server/web/MessageDto.kt`(discriminated union)、`MessageReader.kt`(统一分页/搜索读取)、`ReplicaReadContext.kt`;解析在 `XmlParse.kt`。前端不再解析消息 XML 或推导 `kind`。
- 前端渲染:`WeChatSyncServer/web/src/features/main/ChatView.tsx`。
- 前端请求 module:`web/src/lib/client.ts`(领域方法、媒体引用解析、Transport seam)与 `clientContext.tsx`;视图只通过 `useWechatClient()` 调用。预览/测试注入 fake `Transport` 或 `WechatClient`,禁止覆写 `window.fetch`、禁止在视图里拼 `/api/web` 路径。
- DTO 契约唯一源是 Kotlin serializer 描述符:生成器 `src/test/kotlin/com/wechatsync/server/ContractGenerator.kt` 生成 `web/src/lib/generated/contract.ts` 与 `contract.json`,生成物入库且禁止手改。修改 DTO 后运行:
  - `cd WeChatSyncServer && gradlew.bat generateWebContract`
  - 校验:`gradlew.bat verifyWebContract`(`test` 已依赖它);前端使用生成类型,`types.ts` 只保留 UI 专用类型。
- 卡片视觉验收:`cd WeChatSyncServer/web && npm run preview:cards`,打开 `http://127.0.0.1:5175/static/preview-cards.html`(预览注入 fake Transport)。
- 截图测量:`python tools/visual/measure_cards.py <png> [--color RRGGBB]`。
## 真实截屏采样
- `tools/capture/README.md`;输出目录 `captures/` 不入库。
## 构建与测试
- 前端:`cd WeChatSyncServer/web && npm run build && npm test`。
- 服务端:`cd WeChatSyncServer && gradlew.bat test`;重点测试:`CardMessageXmlTest`、`FtsRecoveryTest`、`WebQueriesTest`、`ClientCompatTest`。
- 数据库同步契约扩展:`POST /api/sync/database-changes` 响应含 `indexErrors`(FTS 失败时仍返回 200 与 `applied`/`watermarks`);dirty 标记保存在 FTS 库 `_sync_meta` 的 `fts:dirty`。
