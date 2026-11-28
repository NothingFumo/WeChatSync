# 契约 v1:单一协议收敛(对接兼容层的终态)

对接 WeChatSync 客户端时,先做了服务器兼容适配(双头名/分片/键名别名/双密钥入口),
随后按最佳设计收敛为**契约 v1 单一协议**:

- **文件镜像**:`POST /api/sync/files`,单一头名 `X-Account`/`X-Path`/`X-Sha256`/`X-Mtime`;
  支持分片协议(`X-Upload-Id`/`X-Chunk-Index`/`X-Chunk-Total`,服务器落片+末片组装+uploadId 幂等),
  客户端按单请求上传(≤ 百 MB 无分片需求),分片为服务器兼容能力;
- **密钥**:单一入口 = files 端点相对路径 `keys/<wxid>/<时间戳>.txt`(服务器转存密钥专区),
  独立 `/api/sync/keys` 端点移除;
- **行级同步**:`rows[].tableName/rowId` 单一键名(别名兼容移除),`_sync_meta` 行级水位幂等
  (客户端 batchId/highWatermark 忽略——批次级去重存在批内部分失败重试丢数据风险);
- **消息分页**:重建库自动补 `COALESCE(sort_seq, create_time*1000)` 表达式索引 + 跨库 k 路归并;
- **媒体解密**:单飞队列(磁盘缓存 + 同 md5 并发合并 + 有界线程池限流)。

契约由 `ClientCompatTest` 双向锁定(头名/密钥转存/键名/幂等/索引/撤回关联)。

- **Status**: accepted(替代先前"双兼容过渡态"决策)
- **Considered Options**: 长期保留双兼容(维护双份解析,否);契约 v1 单一 + 测试锁定(采纳)。
- **Consequences**: 客户端与服务器同步收敛(两端已提交);兼容层删除后契约面收窄,后续演进以 v1 为基线。
