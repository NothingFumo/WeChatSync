package com.wechatsync.server.db

import java.nio.file.Path

/**
 * 重建库的语义表约定：客户端库内触发器写入这些表（归档表、朋友圈归档、墓碑），
 * 行级同步把它们送到服务端。写入端（[ReplicaDatabase]）与读取端
 * （[com.wechatsync.server.web.WebQueries]）都从这里取名字，不再各自拼字面量。
 */
object ReplicaSchema {
    /** 防撤回归档表前缀：`_wcs_anti_revoke_archive_<源表>`。 */
    const val ARCHIVE_PREFIX = "_wcs_anti_revoke_archive_"

    /** 朋友圈删除归档表。 */
    const val SNS_ARCHIVE_TABLE = "_wcs_sns_timeline_archive"

    /** 朋友圈主表（归档后对主表执行删除）。 */
    const val SNS_SOURCE_TABLE = "SnsTimeLine"

    /** 删除墓碑表：`_wcs_tombstone(target, key_value, deleted_at)`。 */
    const val TOMBSTONE_TABLE = "_wcs_tombstone"

    const val SESSION_SOURCE_TABLE = "SessionTable"
    const val CONTACT_SOURCE_TABLE = "contact"

    /** 墓碑 target → (目标表, 业务键列) 白名单，避免墓碑成为任意删表的入口。 */
    val TOMBSTONE_TARGETS: Map<String, Pair<String, String>> = mapOf(
        "session" to (SESSION_SOURCE_TABLE to "username"),
        "contact" to (CONTACT_SOURCE_TABLE to "username"),
    )

    fun archiveTable(sourceTable: String): String = ARCHIVE_PREFIX + sourceTable

    fun isArchiveTable(tableName: String): Boolean = tableName.startsWith(ARCHIVE_PREFIX)

    fun archiveSourceOf(tableName: String): String = tableName.removePrefix(ARCHIVE_PREFIX)

    /** FTS 库角色：按重建库文件名判断（[ReplicaStore] 打开时把结果显式传给写入端）。 */
    fun isFtsDb(path: Path): Boolean {
        val name = path.fileName?.toString() ?: return false
        return name.contains("message_fts.db", ignoreCase = true)
    }

    const val FTS_SHARD_COUNT = 4

    fun ftsTable(shard: Int): String = "message_fts_v4_$shard"

    fun ftsAuxTable(shard: Int): String = "message_fts_v4_aux_$shard"

    const val FTS_RANGE_TABLE = "message_fts_v4_range"

    /** FTS5 影子内容表（只写虚拟表，由 FTS5 维护）。 */
    fun isContentShadowTable(tableName: String): Boolean =
        tableName.endsWith("_content", ignoreCase = true)

    /** 会话消息区间删除记录表（触发 FTS 删除）。 */
    fun isSessionDeleteInfoTable(tableName: String): Boolean =
        tableName.endsWith("_session_delete_info", ignoreCase = true)
}
