# 会话消息流收敛为 chat feed module

- **Status**: accepted
- **Context**: ADR-0019 把消息分页、搜索筛选、锚点、滚动与局部 UI 状态保留在 `ChatView`，同时 `live-refresh` module 又持有最新消息快照并自行 merge，导致同一会话出现两份消息列表与两次 merge；搜索条件到 `MessageQuery` 的映射、日期转换、polling gate 与命中步进都在不可测的视图状态里。`ChatView` 还重复实现了 `useIsDesktop`，`MomentsView` 重复日期→epoch 转换。

## Decision

1. **chat feed module**：`web/src/lib/chatFeed.ts` 是会话消息流的唯一状态源（`createChatFeed`）。它拥有分页与 `nextBefore` 游标、搜索条件（query/kind/sender/fromDate/toDate）到 `MessageQuery` 的映射、日期→epoch 转换、anchor/命中步进、live merge 与 polling gate；`chatFeedReact.ts` 作为 React adapter 暴露 `useChatFeed` 快照与操作。原 `mergeLatestMessages`、`canPollLiveMessages` 与 `latestMessages` 快照收敛进 chat feed。
2. **live-refresh module**：保留 sessions 轮询、visibility 暂停、selected-session 一致性与共享 polling cadence，并暴露 `onTick(listener)`；不再持有消息快照。chat feed 经 `onTick` 拉取最新页并 merge 进自己的单一消息列表。
3. **ChatView**：只保留布局、滚动、lightbox、导出与输入控件；不再直接调用 client，不再维护 messages/query/anchor/hit 状态。复用 `lib/use-is-desktop.ts` 的 `useIsDesktop`（删除本地重复实现）。
4. **日期区间转换**：`web/src/lib/dateRange.ts` 的 `dateRangeToEpoch` 由 chat feed 与 `MomentsView` 共用。
5. **测试面**：`chatFeed.test.ts` 经 module interface 覆盖条件映射、日期/revoke 参数、分页、anchor/hit、live merge、轮询暂停与退订；`liveRefresh.test.ts` 覆盖 sessions、visibility 与共享 `onTick` cadence；`chatFeedReact.test.tsx` 覆盖 React adapter；`ChatView` 的渲染模块（ADR-0016）保持不变。

## Consequences

- 修订 ADR-0019 第 3、4 条：`ChatView` 不再保留分页/搜索/锚点状态；live-refresh 不再拥有最新消息快照与 merge。
- 保留 ADR-0017 的 `WechatClient` interface seam（chat feed 只经 `WechatClient` 取数）与 ADR-0016 的 message rendering module（`MessageRows` 布局/导出复用不变）。
- 可观察差异：搜索/筛选/锚点上下文下暂停 live 轮询，清空后恢复；后台轮询失败静默保留快照；Enter 提交查询仍按 trim 处理；滚动与导出行为保持。
