# 加密重建库、撤回删除同步与 FTS 行级同步

服务器不再保存明文副本库，也不再把行级通道降级为“仅确认”：行级同步把客户端行写入**用 dbKey 加密的服务器库**，网页直接打开加密库查询；撤回按“归档保留 + 主库同步删除”实现；`message_fts.db` 走行级同步，服务器用自编 SQLCipher + `MMFtsTokenizer` 重建索引。

- **Status**: accepted

## 决策

1. **加密重建库**：服务器按客户端 `db_storage/**/*.db` 一一建库，库文件仍是 `data/accounts/<wxid>/db/<relpath>.sqlite`，但内容用 SQLCipher 加密——参数与微信库一致（page 4096 / HMAC-SHA512 / KDF 256000 / AES-256-CBC），密钥为 32 字节裸 dbKey（`sqlite3_key`）。明文副本功能删除。
2. **同步协议 v2**：`rows[].values` 的值带类型（text/int/real/blob-base64/null），压缩列与二进制列无损传输；服务器解码后写回 BLOB。
3. **压缩列原样**：`WCDB_CT_* != 0` 的列按压缩列规则（`(compressedType << 1) | isBlob`）原样存储压缩 blob，不做解压写入；网页查询时用 zstd 解压再渲染。
4. **撤回删除同步**：保留客户端 `anti_revoke_capture_delete_*` 触发器（仅装在有 `local_type` 列的消息表），归档表 `_wcs_anti_revoke_archive_<表>` 增加 `_wcs_source_rowid` 列并建 `server_id` 索引；归档行随行级同步到达服务器后，服务器对主库执行幂等删除（`server_id` 优先，回退 `_wcs_source_rowid`），归档表只增不删。展示默认与客户端一致；可选“原文 + 标记”模式从归档表取原文。
5. **库世代与合并**：客户端以“文件身份变化 或 水位缩水”判定库重建，世代状态存客户端状态文件；检测到重建后该库游标归零、全量重读。服务器统一写路径：先按 `server_id` 去重（空值回退 `create_time + local_type + content hash`），不存在则插入；冲突时 `local_id` 用 `MAX(local_id)+1` 追加，展示按时间排序。
6. **FTS 行级同步**：`message_fts.db` 不走文件镜像；行级同步其内容/辅助/删除范围表（`message_fts_v4_*_content`、`_aux_*`、`_range`、`_session_delete_info`、`name2id`），不同步 `_data`/`_idx`/`_docsize` 索引块；服务器重建 `message_fts_v4_0..3` 虚拟表并在每批后维护索引。`_session_delete_info` 的 `[start_local_id,end_local_id]` 到达后删除对应虚拟表与 `_aux` 行；`_range.end_local_id` 用于搜索范围过滤。
7. **原生库**：服务器两端使用自编=`SQLCipher 4.1.0 + FTS5 + MMFtsTokenizer`（Windows MSVC / Linux gcc），导出 `sqlite3_*` + `wcs_mmfts_register`；产物、构建脚本与 SHA256 入库。客户端继续用微信 `sqlcipher.dll`（FTS 虚拟表不可读，客户端只读影子表/普通表，不需要 tokenizer）。
8. **搜索**：`GET /api/web/{wxid}/search?q=&session=&before=&limit=`；默认只搜主库，`includeRevoked=true` 时 UNION 归档表；只搜消息，排序 `sort_seq DESC`。
9. **密钥与清理**：服务器用 `keys/<wxid>/` 最新 dbKey 开库，失败依次回退历史版本；启动时检测明文库头（`SQLite format 3\0`）并删除历史明文副本。

## Considered Options

- 整库字节快照（原样加密文件）：传输 218MB/683MB 级、WAL 一致性复杂；行级重建更省流量且保留合并语义。
- FTS 整文件快照：简单正确，但 97MB/420MB 周期上传；行级同步内容表 + 服务器重建索引更省流量。
- 明文重建库继续保留：与“去除明文副本”目标冲突。

## Consequences

- 服务器库为**加密重建库**，与客户端库语义一致、物理布局不同（`local_id` 在合并后可重分配）。
- FTS 搜索的删除语义依赖 `_session_delete_info` / `_range`，实现不完整时可能出现“搜到已删除消息”；需在实现中记录并补测。
- 压缩列解压依赖 `zstd-jni`；字典压缩（`CT=Dict`）未实测，遇到时按跳过处理并记录。
- 服务器不再有明文库可人工 `sqlite3` 直读；排障需用带 dbKey 的 SQLCipher 连接。
