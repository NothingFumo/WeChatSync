# WeChatSync 项目导航

只列入口；规则正文以各文档为准。

## 消息渲染与 DTO
- 消息样式、卡片与截屏对照规则：先读 `docs/adr/0016-wechat-native-rendering.md`。
- 服务端解析/DTO：`WeChatSyncServer/src/main/kotlin/com/wechatsync/server/web/XmlParse.kt`、`WebQueries.kt`。
- 前端渲染：`WeChatSyncServer/web/src/features/main/ChatView.tsx`、`web/src/lib/types.ts`。
- 改 DTO 字段时同步 `web/src/lib/contract.json`；校验入口：
  - `cd WeChatSyncServer && gradlew.bat test --tests com.wechatsync.server.ContractSchemaTest --tests com.wechatsync.server.CardMessageXmlTest`
  - `cd WeChatSyncServer/web && npm test -- src/lib/contract.test.ts`
- 卡片视觉验收：`cd WeChatSyncServer/web && npm run preview:cards`，打开 `http://127.0.0.1:5175/static/preview-cards.html`。
- 截图测量：`python tools/visual/measure_cards.py <png> [--color RRGGBB]`。

## 真实截屏采样
- `tools/capture/README.md`；输出目录 `captures/` 不入库。

## 构建与测试
- 前端：`cd WeChatSyncServer/web && npm run build && npm test`。
- 服务端定位测试：`cd WeChatSyncServer && gradlew.bat test --tests com.wechatsync.server.CardMessageXmlTest --tests com.wechatsync.server.ContractSchemaTest`。
