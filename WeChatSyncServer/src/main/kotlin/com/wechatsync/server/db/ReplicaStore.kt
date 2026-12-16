package com.wechatsync.server.db

import com.wechatsync.server.storage.StorageLayout
import org.slf4j.LoggerFactory
import java.io.Closeable
import java.nio.file.Files
import java.nio.file.Path
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

/**
 * 加密重建库的唯一 seam：调用方只说“哪个账号、哪个库相对路径”。
 * key 解析、路径映射、SQLCipher 参数（只读、FTS tokenizer）都在 implementation 内，
 * 同步写入与网页读取跨同一个 interface。
 *
 * ## 只读连接池
 *
 * SQLCipher 打开一次的成本≈一次页面解密（实测 190ms+，与库大小无关而与首页数量相关），
 * 而网页一次请求要跨 11 个 message_*.db 聚合。逐请求新建连接会把一次列表请求推到 2s 级。
 * 因此只读句柄按 (账号, 库路径) 复用：`close()` 不再关闭底层连接，而是归还池；
 * 连接由本对象持有，进程内生命周期。
 *
 * 并发安全：sqlite3 连接非线程安全，池化句柄自带互斥锁串行化访问
 * （网页查询是短查询，串行化代价远低于重复打开）。
 */
class ReplicaStore(
    private val layout: StorageLayout,
    private val keyProvider: (String) -> String?,
) {
    private val log = LoggerFactory.getLogger("ReplicaStore")

    /** 池化只读连接：`lastUsedMs` 仅用于观测，不做主动淘汰（库数=账号数×11，量级可控）。 */
    internal class Pooled(val db: SqlcipherDb) {
        val lock = ReentrantLock()
        @Volatile var lastUsedMs: Long = System.currentTimeMillis()

        /**
         * 表名缓存：`hasTable` 原本每次扫 `sqlite_master`（实测 10–20ms），
         * 一次搜索要跨 4 个分片 × 2 张表 + 每个消息库探测，累计到百毫秒级。
         * 用 `PRAGMA schema_version` 判断失效——建表/删表才会变。
         */
        var schemaVersion: Long = -1
        var tables: Set<String> = emptySet()
    }

    private val pool = ConcurrentHashMap<String, Pooled>()
    private val poolLock = Any()

    /** 表 → 所在 message_*.db 的索引：避免为每条命中逐库 `hasTable` 探测。 */
    private val tableIndex = ConcurrentHashMap<String, Path>()

    fun openRead(wxid: String, dbRelativePath: String): ReplicaHandle? {
        val path = layout.resolveDbTarget(wxid, dbRelativePath) ?: return null
        return openReadPath(wxid, path)
    }

    fun openReadPath(wxid: String, path: Path): ReplicaHandle? {
        if (!Files.isRegularFile(path)) return null
        val key = keyProvider(wxid) ?: return null
        val poolKey = wxid + "|" + path.toAbsolutePath()
        val pooled = pool[poolKey] ?: synchronized(poolLock) {
            pool[poolKey] ?: runCatching {
                val isFts = ReplicaSchema.isFtsDb(path)
                Pooled(SqlcipherDb.open(path, key, readOnly = true, registerTokenizer = isFts))
            }.onFailure {
                log.warn("打开加密库失败 {}: {}", path.fileName, it.message)
            }.getOrNull()?.also { pool[poolKey] = it }
        } ?: return null
        pooled.lastUsedMs = System.currentTimeMillis()
        return ReplicaHandle(pooled.db, pooled.lock, pooled = true, schemaCache = pooled)
    }

    /** 返回实际写入行数；路径非法或缺少 dbKey 返回 null。 */
    fun applyBatch(wxid: String, dbRelativePath: String, schema: List<String>, rows: List<SyncedRow>): Int? =
        applyBatchReport(wxid, dbRelativePath, schema, rows)?.applied

    /** 同步写入并返回派生索引失败报告；路径非法或缺少 dbKey 返回 null。 */
    fun applyBatchReport(
        wxid: String,
        dbRelativePath: String,
        schema: List<String>,
        rows: List<SyncedRow>,
    ): ApplyReport? {
        val path = layout.resolveDbTarget(wxid, dbRelativePath) ?: return null
        val key = keyProvider(wxid) ?: return null
        return ReplicaDatabase.open(path, key, isFts = ReplicaSchema.isFtsDb(path)).applyBatchReport(schema, rows)
    }

    /** 启动时扫描带 dirty 标记的 FTS 库并尝试重建；失败只记录，不阻止服务启动。 */
    fun recoverDirtyFts() {
        val dir = layout.accountsDir
        if (!Files.isDirectory(dir)) return
        runCatching {
            Files.list(dir).use { accounts ->
                accounts.filter { Files.isDirectory(it) }.toList().forEach { accountDir ->
                    val wxid = accountDir.fileName.toString()
                    val path = layout.resolveDbTarget(wxid, "db_storage/message/message_fts.db") ?: return@forEach
                    if (!Files.isRegularFile(path)) return@forEach
                    val key = keyProvider(wxid) ?: return@forEach
                    runCatching { ReplicaDatabase.open(path, key, isFts = true).recoverDirtyFts() }
                        .onFailure { e -> log.warn("启动恢复 FTS 失败 {}: {}", wxid, e.message) }
                }
            }
        }.onFailure { e -> log.warn("扫描 FTS 恢复库失败: {}", e.message) }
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

    /**
     * 定位某张消息表所在的库：先查索引，未命中再逐库 `hasTable` 探测并回填。
     * 消息表按 md5 分片写入固定库，索引一旦建立长期有效。
     */
    fun messageDbForTable(wxid: String, table: String): Path? {
        val indexKey = wxid + "|" + table
        val cached = tableIndex[indexKey]
        if (cached != null) {
            if (Files.isRegularFile(cached)) return cached
            tableIndex.remove(indexKey)
        }
        for (path in listMessageDbs(wxid)) {
            val handle = openReadPath(wxid, path) ?: continue
            if (handle.hasTable(table)) {
                tableIndex[indexKey] = path
                return path
            }
        }
        return null
    }
}

/**
 * 只读句柄：调用方拿到查询能力，不接触 key/路径/打开参数。
 *
 * 池化构造时 `close()` 是空操作——底层连接由 [ReplicaStore] 持有并跨请求复用；
 * 非池化构造（测试/临时）仍按普通 Closeable 关闭。
 */
class ReplicaHandle internal constructor(
    private val db: SqlcipherDb,
    private val lock: ReentrantLock?,
    private val pooled: Boolean = true,
    private val schemaCache: ReplicaStore.Pooled? = null,
) : Closeable {
    fun query(sql: String, params: List<Any?> = emptyList()): List<Map<String, Any?>> =
        withLock { db.query(sql, params) }

    fun queryOne(sql: String, params: List<Any?> = emptyList()): Map<String, Any?>? =
        withLock { db.queryOne(sql, params) }

    /** 表是否存在：池化句柄按 `schema_version` 缓存整库表名，避免每次扫 `sqlite_master`。 */
    fun hasTable(table: String): Boolean {
        val cache = schemaCache
            ?: return runCatching {
                queryOne("SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name = ?", listOf(table)) != null
            }.getOrDefault(false)
        return withLock {
            val version = runCatching {
                (cache.db.queryOne("PRAGMA schema_version")?.values?.firstOrNull() as? Number)?.toLong()
            }.getOrNull() ?: return@withLock false
            if (version != cache.schemaVersion) {
                cache.tables = runCatching {
                    cache.db.query("SELECT name FROM sqlite_master WHERE type IN ('table','view')")
                        .mapNotNull { it["name"] as? String }
                        .toSet()
                }.getOrDefault(emptySet())
                cache.schemaVersion = version
            }
            table in cache.tables
        }
    }

    private inline fun <T> withLock(block: () -> T): T =
        if (lock != null) lock.withLock { block() } else block()

    override fun close() {
        if (!pooled) db.close()
    }
}
