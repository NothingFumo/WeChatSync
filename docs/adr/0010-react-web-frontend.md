# 网页端重写为 React（Vite）+ shadcn/ui

## 决策

- 网页端从原生 JS 重写为 **Vite + React 19 + TypeScript** 单页应用，路由用 React Router 的 `HashRouter`（Ktor 只托管 `/` 与 `/static`，哈希路由不需要服务端回退规则）。
- 样式用 **Tailwind CSS v4**，交互原语用 **shadcn/ui**（Radix：Collapsible / Dialog / Slot）。
- 源码在 `WeChatSyncServer/web`，`vite build` 直接输出到 `WeChatSyncServer/src/main/resources/static`（`base=/static/`）；服务端保持零 Node 运行时依赖，构建产物入库。
- 公众号/服务号折叠由服务端 `sessions` 接口新增 `category` 字段（`biz_info.type == 1` → 服务号，其余 → 订阅号）；前端把 `gh_*` 会话折叠为「订阅号」「服务号」两组，`brandsessionholder` / `brandservicesessionholder` 没有消息表，仅作为组元信息，不单独作为聊天打开。

## 备选

- **Next.js**：SSR/RSC 对本地单用户工具没有收益，反而引入 Node 进程、路由回退与部署复杂度；静态导出同样没有收益。
- **Remix / React Router 框架模式**：同为服务端渲染取向，问题同上。
- **继续原生 JS**：会话折叠、分页与状态同步已难以维护，放弃。

## Consequences

- 开发与发布需要 Node/pnpm（`pnpm dev` / `pnpm build`），运行期服务端仍只需要 JRE。
- `SessionDto` 新增可选字段 `category`，既有调用方按未知字段忽略，契约向后兼容。
- 构建产物带内容哈希，`index.html` 引用的资源随构建更新；原有 `app.js` / `style.css` 删除。

## 补充（头像与朋友圈媒体）

- 头像优先读 `head_image.db` 的 `image_buffer` BLOB（行级同步已覆盖），`temp/head_image` 文件只作回退；前端按 username 请求 `/avatar`，失败回退首字母头像。
- 朋友圈媒体直链校验 `MicroMessenger Client` UA，且**不能带 Referer**（带 Referer 会返回“暂时无法查看”占位图）；图片 URL 需拼 `token` 与 `idx=1`。
- 图片/视频内容为 ISAAC-64 keystream XOR（视频只加密前 128KB）；服务端 `/sns-media` 只代拉并缓存加密原始字节，解密在浏览器用微信 `wasm_video_decode.wasm` 完成（`web/public/wasm`，按需加载），避免在 Kotlin 侧实现微信内部变体。
- 视频先在浏览器整段下载后解密头部再生成 Blob 播放；图片解密后直接用 Blob 展示，失败保留灰色占位。
