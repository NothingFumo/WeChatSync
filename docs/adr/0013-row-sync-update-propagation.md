# 行级同步：不装全量变更日志，改用小表周期性重读 + 服务端业务主键 upsert

前期调研记录 推荐「库内触发器变更日志 + rowid 兜底」作为增量主路径。本轮重新评估后**不采纳全量变更日志**，改为更便宜的替代方案，并记录不做的理由。

- **Status**: accepted
- **Considered Options**:
  - **全量 `_wcs_change_log`（AFTER INSERT/UPDATE/DELETE 三触发器）**：否决。消息表写入是微信最热的路径，每个 INSERT 多一次库内写；而它解决的问题在本项目里大半已由上一条 ADR（库内 `BEFORE DELETE` 归档）覆盖。
  - **只给需要捕获删除的表装 DELETE 触发器**：删消息已由归档触发器覆盖；`contact` / `SessionTable` 的"删除"其实是 `delete_flag` / `is_hidden` 这类**标志位 UPDATE**，DELETE 触发器同样捕获不到。
  - **小表周期性整表重读 + 服务端按业务主键 upsert（采纳）**。
- **Consequences**:

## 真正的缺口是 UPDATE，不是 DELETE

`DatabaseRowReader` 只读 `rowid > cursor`，**只覆盖 INSERT**。微信侧改备注、置 `delete_flag`、更新未读数与会话摘要都是原地 UPDATE，rowid 不变，因此永远到不了服务器。而 `_sync_meta` 的 `(表, rowid)` 永久去重又让"重读整表"也失效——重读的行被当成"已同步"跳过。

## 决策

1. **客户端**：`contact.db` / `session.db` 每 30 分钟重置游标、整表重读（`DatabaseSyncService.ReconcileLoop`）。这两张表体量小（实测 contact 2,873 行 / session 317 行），成本远低于在微信库里装触发器，也不触碰微信的写入路径。
2. **服务端**：没有 `server_id` 的表按业务主键幂等——优先 `id`（contact 的自增主键），其次 `username`（SessionTable / biz_info）；命中既有行就 UPDATE。
3. **去重收窄**：`_sync_meta` 的 (表,rowid) 永久去重只保留给既无 `server_id` 又无业务主键的表，保住重放幂等，其余放行。
4. **补索引**：为 `username` / `id` 建索引，避免每行更新退化成全表扫描。

## 删除墓碑：会话与联系人（已实现）

整表重读只能读到"还在的行"，读不到"已经不存在的行"——所以在删掉一个会话或联系人后，服务端会永远留着它。**整表替换**（服务端删掉不在本批的行）被否决：分批读取 + 网络中断下会误删。

改为墓碑（tombstone）：把删除翻译成一次插入。

- **客户端**：`SessionTable` 与 `contact` 各装一个 `AFTER DELETE` 触发器，往同一张 `_wcs_tombstone(seq AUTOINCREMENT, target, key_value, deleted_at)` 追加一行（`target` = `session` / `contact`，`key_value` = `username`）。触发器是 AFTER DELETE、不 RAISE、不改原行，微信删除照常完成——已在真实库副本上验证：`session.db` 317 → 316 行、`contact.db` 2873 → 2872 行，墓碑各新增 1 行。
- **同步**：无需改协议——墓碑表是普通表、只增不删，rowid 水位自然覆盖。
- **服务端**：`_wcs_tombstone` 行到达时先保留墓碑行（幂等依据），再按**白名单** `target -> (表名, 键列)` 删掉对应行（`session -> SessionTable.username`、`contact -> contact.username`）。白名单保证墓碑不能成为任意删表的入口。
- **边界 1（乱序）**：同一批内若"先删后建"，表名字典序会让新行先写、墓碑后删，可能误删刚重建的行；由客户端 30 分钟整表重读自愈。
- **边界 2（隐藏 ≠ 删除）**：`contact.delete_flag=1`（删好友）与 `SessionTable.is_hidden=1`（折叠/隐藏）都是 UPDATE，不是物理 DELETE——走业务主键 upsert 覆盖，不产生墓碑，也不需要墓碑。

## 仍不接受的

- **消息表的 UPDATE 仍不同步**：微信不支持编辑消息，唯一相关的是撤回（DELETE），已由归档触发器覆盖。
- **rowid 重用**：删除最大行后再插入会复用 rowid 而被水位跳过。归档表只增不删（rowid 单调）已覆盖撤回场景，普通消息行微信不删，风险接受。

## 附带修复：checkpoint 定时落盘

`SyncCheckpointStore` 的注释写着"累积 100 次或 10s 定时"，实现只有计数一条路径。历史 backlog 每 20 个文件停 200ms，几十分钟也攒不满 100 条，进程被杀就丢掉整段进度、下次全量重扫重传。补 10s 定时刷盘 + `Dispose` 时刷一次。

## 分片上传断点续传（已实现）

原实现中断后从 `index=0` 全量重传：`uploadId` 稳定、服务端也幂等覆盖，但客户端从不问进度。

- **协议**：`HEAD /api/sync/files`，请求头 `X-Upload-Id`；响应头 `X-Chunk-Received` 为已落分片索引的逗号分隔列表（如 `0,1,2`）。响应 204，无 body。
- **客户端**：上传前查一次，跳过已落分片；**末片始终重发**——服务端的组装动作挂在末片上，若上次末片已落却未组装成功，跳过就再也补不了组。
- **兼容**：既有服务端没有该路由或返回非 2xx 时，客户端按空集处理，退化为整文件重传，不影响正确性。

## 附带修复：`_sync_meta` 只给"无法按键幂等"的行记账

`_sync_meta` 只增不删，原实现对每一行都写一条 `(表,rowid)`：消息库百万行就是百万条记录，且没有任何修剪路径。

收窄为：只有既无有效 `server_id`、又无业务主键的行才逐行记 meta（这类行确实只能靠 rowid 判重）。消息行靠 `server_id` upsert 幂等、contact/session 靠业务主键 upsert 幂等，都不再占用这张表。重放幂等由 `ReplicaUpsertTest` 固定。

存量记录未做一次性清理——它只是不再增长；若要回收，可按 `key LIKE 'row:%'` 分批删除后由重放重建。
