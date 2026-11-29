package com.wechatsync.server.db

import com.wechatsync.server.storage.StorageLayout
import org.slf4j.LoggerFactory
import java.io.Closeable
import java.nio.file.Files
import java.nio.file.Path

/**
 * 加密重建库的唯一 seam：调用方只说“哪个账号、哪个库相对路径”。
 * key 解析、路径映射、SQLCipher 参数（只读、FTS tokenizer）都在 implementation 内，
 * 同步写入与网页读取跨同一个 interface。
 */
class ReplicaStore(
    private val layout: StorageLayout,
    private val keyProvider: (String) -> String?,
) {
    private val log = LoggerFactory.getLogger("ReplicaStore")

    fun openRead(wxid: String, dbRelativePath: String): ReplicaHandle? {
        val path = layout.resolveDbTarget(wxid, dbRelativePath) ?: return null
        return openReadPath(wxid, path)
    }

    fun openReadPath(wxid: String, path: Path): ReplicaHandle? {
        if (!Files.isRegularFile(path)) return null
        val key = keyProvider(wxid) ?: return null
        val isFts = path.toString().replace('\\', '/').contains("message_fts.db")
        return runCatching {
            ReplicaHandle(SqlcipherDb.open(path, key, readOnly = true, registerTokenizer = isFts))
        }.onFailure { log.warn("打开加密库失败 {}: {}", path.fileName, it.message) }.getOrNull()
    }

    /** 返回实际写入行数；路径非法或缺少 dbKey 返回 null。 */
    fun applyBatch(wxid: String, dbRelativePath: String, schema: List<String>, rows: List<SyncedRow>): Int? {
        val path = layout.resolveDbTarget(wxid, dbRelativePath) ?: return null
        val key = keyProvider(wxid) ?: return null
        return ReplicaDatabase.open(path, key).applyBatch(schema, rows)
    }

    fun listMessageDbs(wxid: String): List<Path> {
        val dir = layout.dbDir(wxid).resolve("db_storage/message")
        if (!Files.isDirectory(dir)) return emptyList()
        return runCatching {
            Files.list(dir).use { stream ->
                stream.filter {
                    it.fileName.toString().startsWith("message_") &&
                        it.fileName.toString().endsWith(".sqlite")
                }.sorted().toList()
            }
        }.getOrDefault(emptyList())
    }
}

/** 只读句柄：调用方拿到查询能力，不接触 key/路径/打开参数。 */
class ReplicaHandle internal constructor(private val db: SqlcipherDb) : Closeable {
    fun query(sql: String, params: List<Any?> = emptyList()): List<Map<String, Any?>> = db.query(sql, params)

    fun queryOne(sql: String, params: List<Any?> = emptyList()): Map<String, Any?>? = db.queryOne(sql, params)

    fun hasTable(table: String): Boolean = runCatching {
        queryOne("SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name = ?", listOf(table)) != null
    }.getOrDefault(false)

    override fun close() {
        db.close()
    }
}
