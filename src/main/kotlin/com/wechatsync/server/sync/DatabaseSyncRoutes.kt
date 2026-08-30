package com.wechatsync.server.sync

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Routing

/**
 * POST /api/sync/database-changes:数据库行级变更同步。
 * 请求体 JSON:
 * - databaseRelativePath:微信库相对路径(如 db_storage/message/message_0.db)
 * - schema:DDL 列表(首同步携带,服务器幂等执行)
 * - rows:[{tableName, rowId, values}] 按 (表,rowid) 增量 upsert
 * - watermarks:[{tableName, rowId}] 同步水位(幂等推进)
 * - hasMoreRows / changeKind / rowReadStatus / rowReadError:读取状态
 * 落盘:data/accounts/<wxid>/db/<path>.sqlite(明文重建库)
 */
fun Routing.databaseSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    // 实现见后续提交
}
