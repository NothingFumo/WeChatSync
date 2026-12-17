# 上传分级与 tar 批包（适配真实数据规模）

真实备份样本**101,106 个文件 / 21GB**,其中 **84% <100KB**
(`.dat` 图片 88,788 个),而 ≥100MB 的 5 个大文件都在 `db_storage`(已由行级单通道覆盖)。
原"逐文件单请求"设计会产生 8.5 万次往返,与真实规模不匹配。

改为按大小分级:

| 通道 | 阈值 | 方式 |
|---|---|---|
| 批包 | <1MB | 累积 tar(≤8MB / ≤500 文件 / 空闲 5s),`POST /api/sync/files-batch` |
| 单体 | 1MB–4MB | `POST /api/sync/files` 单请求 |
| 分片 | >4MB | `X-Upload-Id`/`X-Chunk-*`,2MB/片(服务端落片+末片组装) |

阈值均为 `SyncConfig` 配置项（`SmallFileThreshold`、`ChunkThreshold`、`ChunkSize`、`BatchMaxBytes`、`BatchMaxFiles`、`BatchMaxDelay`）。
2026-12 调参后采用 4MB/2MB 分片与 8MB/500 批包上限，以同时约束客户端峰值内存与请求数；该数值取代原 10MB/8MB 与 64MB/2000 方案。

- tar 由客户端 `TarPackWriter` 写(极简 ustar),服务端 `TarExtractor` 读(路径白名单、大小上限);
  不用 zip——`.dat`/图片已压缩,压缩收益接近零。
- 批包以账号为界,不与单文件通道混包;`X-Path` 做 URL 编码以支持中文文件名。

- **Status**: accepted
- **Considered Options**: 仅提高并发(往返次数不减);zip 压缩(收益低、需依赖);分级 + tar 批包(采纳)。
- **Consequences**: 请求数与内存占用降到包数量级;批包是重传最小单元;
  批包内文件不做独立 sha 校验(整包 sha 校验),单文件损坏由后续变更重新打包覆盖。
