# 语义表契约收口到 ReplicaSchema

客户端库内触发器写入的语义表（防撤回归档、朋友圈归档、墓碑）是客户端与服务端共享的契约。
服务端写入端 `ReplicaDatabase` 与读取端 `WebQueries` 过去各自拼表名字符串：改名或新增一类语义表
要改两处，漏改就静默查空。墓碑机制落地时已经暴露了这一点。

- **Status**: accepted
- **Decision**
  - `ReplicaSchema`（服务端 `db` 包）成为语义表命名的唯一来源：归档表前缀/拼接函数、朋友圈归档表、
    墓碑表与 target 白名单、FTS 分片表/`_aux`/`_range` 名字、`isFts` 角色判定。
  - `ReplicaDatabase.applyBatch` 不再写 `when` 分支，改为查「表角色 → handler」注册表；
    新增一类语义表只加一行注册。
  - FTS 库角色由 `ReplicaStore` 打开时经 `ReplicaSchema.isFtsDb(path)` 判定并显式传给
    `ReplicaDatabase`，写入端不再从路径字符串自己猜。
  - 读取端（`WebQueries`）的归档表名与 FTS 表名同样从 `ReplicaSchema` 取。
- **Consequences**
  - 新增/改名语义表只改 `ReplicaSchema` + 对应 handler，读取端不用跟着换字面量；
  - 客户端侧仍用自己的常量（跨语言），契约由 `CONTEXT.md` 与本 ADR 记录；
  - 测试显式传入库角色（如 `FtsDeleteTest` 的 `isFts = true`），不再依赖路径包含关系。
