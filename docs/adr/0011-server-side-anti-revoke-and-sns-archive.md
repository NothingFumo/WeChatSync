# 服务端防撤回/防删除：归档触发器的库内归档 + 服务端联合展示


- **Status**: accepted
- **Considered Options**:
  - 微信客户端补丁/DLL：与“仅服务端”矛盾。
  - 纯轮询：删除不可见，无法构成防撤回。
- **Consequences**:
  - 消息库：沿用 `anti_revoke_capture_delete_<表>`（BEFORE DELETE，`OLD.local_type != 10000`），归档表 `_wcs_anti_revoke_archive_<表>`；服务端按 `server_id`（回退 `_wcs_source_rowid`）幂等删除主行，归档只增不删。
  - 朋友圈：`sns.db` 的 `SnsTimeLine` 安装 `sns_archive_capture_delete`（BEFORE DELETE，无 `local_type` 条件），归档表 `_wcs_sns_timeline_archive`（结构克隆 + `_wcs_source_rowid` + `_wcs_deleted_at`）；服务端按 `tid` 删除主行，`moments` 查询主表 UNION 归档（主表优先）。
  - 媒体：消息附件已由文件镜像保留；朋友圈媒体由 `/sns-media` 代拉并写 `media-cache`，删除后命中缓存。媒体 URL 仍在归档行 XML 中。
  - 发送者过滤：**不在触发器里按 `self_id` 过滤**（不同消息库的 self_id 常量不同：message_0=1、message_2~6=2、biz_message_0=3、message_1=5），全量归档，展示层按 `real_sender_id` 区分“对方撤回/自己删除”。
  - 错误规避：触发器不使用 `RAISE(IGNORE)`、不写虚拟表；显式列清单（避免 `SELECT *` 列数漂移）；逐表 try/catch，单表失败不中断部署；归档表建表用 `CREATE TABLE AS SELECT … WHERE 0`。
  - 部署范围：`TriggerDeployer` 从仅 `message/*.db` 扩展到 `message/*.db` + `sns/sns.db`；新表/新库由现有文件事件与 60s 节流重试补装。
