package com.wechatsync.server.db

import java.nio.file.Path
import java.util.concurrent.ConcurrentHashMap
import java.util.Base64
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.put
import org.slf4j.LoggerFactory

/** 一行同步数据:表名 + SQLite rowid + 列值映射 */
data class SyncedRow(
    val tableName: String,
    val rowId: Long,
    val values: Map<String, Any?>,
)

/** 一条派生索引失败记录：主数据已提交，但 FTS 库需要重建/重试并留下可观测错误。 */
data class IndexFailure(
    val table: String,
    val rowId: Long,
    val message: String,
)

data class ApplyReport(
    val applied: Int,
    val indexErrors: List<IndexFailure> = emptyList(),
)

/**
 * 单个微信数据库的**加密重建库**(message_*.db 等)。
 *
 * - 服务器用 dbKey 写 SQLCipher 库,磁盘无明文副本;
 * - 统一写路径:先按 `server_id` 定位,存在则更新,不存在则插入;
 * - 插入时客户端 `local_id` 冲突(客户端删库重建后重号)则改用 `MAX(local_id)+1`,
 *   合并语义由展示层按时间排序保证;
 * - 归档表 `_wcs_anti_revoke_archive_<表>` 的行到达后,对主表执行幂等删除
 *   (`server_id` 优先,回退 `_wcs_source_rowid`),归档表自身只增不删。
 */
class ReplicaDatabase private constructor(
    val dbPath: Path,
    private val keyHex: String,
    private val isFts: Boolean,
) {
    private val log = LoggerFactory.getLogger("ReplicaDatabase")

    /**
     * 语义表 → 处理器注册表。客户端触发器产生的语义表（归档 / 朋友圈归档 / 墓碑）
     * 在这里一行一类；新增一类语义表不改 applyBatch。
     */
    private typealias RowHandler = (SqlcipherDb, SyncedRow, MutableList<IndexFailure>) -> Unit

    private val semanticHandlers: List<Pair<(String) -> Boolean, RowHandler>> = buildList {
        if (isFts) {
            add(({ _: String -> true }) to ({ db: SqlcipherDb, row: SyncedRow, errors: MutableList<IndexFailure> ->
                handleFtsRow(db, row, errors)
            }))
        }
        add(({ name: String -> ReplicaSchema.isArchiveTable(name) }) to ({ db: SqlcipherDb, row: SyncedRow, _: MutableList<IndexFailure> ->
            handleArchiveRow(db, row)
        }))
        add(({ name: String -> name == ReplicaSchema.SNS_ARCHIVE_TABLE }) to ({ db: SqlcipherDb, row: SyncedRow, _: MutableList<IndexFailure> ->
            handleSnsArchiveRow(db, row)
        }))
        add(({ name: String -> name == ReplicaSchema.TOMBSTONE_TABLE }) to ({ db: SqlcipherDb, row: SyncedRow, _: MutableList<IndexFailure> ->
            handleTombstone(db, row)
        }))
    }

    /**
     * 应用一批变更，返回实际写入行数与 FTS 派生索引失败。
     * 整个批次一个事务；FTS 失败不拖死主数据，但会写入 dirty 标记与重试队列。
     */
    fun applyBatchReport(schemaSqls: List<String>, rows: List<SyncedRow>): ApplyReport {
        if (rows.isEmpty() && schemaSqls.isEmpty()) return ApplyReport(0)
        val lock = pathLocks.computeIfAbsent(dbPath.toString()) { Any() }
        return synchronized(lock) {
            SqlcipherDb.open(dbPath, keyHex, registerTokenizer = isFts).use { db ->
                db.exec("PRAGMA journal_mode=WAL")
                db.beginImmediate()
                try {
                    ensureMetaTable(db)
                    if (isFts) ensureFtsSupport(db)
                    for (sql in schemaSqls) {
                        try {
                            db.exec(sql)
                        } catch (e: SqlcipherException) {
                            if (!isAlreadyExists(e)) log.warn("schema 跳过: {}", e.message)
                        }
                    }
                    ensureIndexes(db)

                    var applied = 0
                    val errors = mutableListOf<IndexFailure>()
                    val seen = querySyncedKeys(db, rows.map { metaKey(it.tableName, it.rowId) })
                    for (row in rows) {
                        val key = metaKey(row.tableName, row.rowId)
                        val serverId = (row.values["server_id"] as? Number)?.toLong()?.takeIf { it != 0L }
                        val idempotentByKey = serverId != null || businessKeyOf(row.values) != null
                        if (!idempotentByKey && !seen.add(key)) continue
                        applyRow(db, row, errors)
                        if (!idempotentByKey) insertMeta(db, key)
                        applied++
                    }
                    if (isFts) {
                        val dirty = getMeta(db, FTS_DIRTY_KEY) == "1"
                        if (errors.isNotEmpty()) {
                            setMeta(db, FTS_DIRTY_KEY, "1")
                        } else if (dirty) {
                            retryPendingFts(db, errors)
                            if (errors.isEmpty()) {
                                deleteMeta(db, FTS_DIRTY_KEY)
                                log.info("FTS dirty 重试完成: {}", dbPath.fileName)
                            } else {
                                setMeta(db, FTS_DIRTY_KEY, "1")
                            }
                        }
                    }
                    db.commit()
                    ApplyReport(applied, errors)
                } catch (e: Exception) {
                    db.rollback()
                    throw e
                }
            }
        }
    }

    /** 兼容原有调用：返回实际写入行数。 */
    fun applyBatch(schemaSqls: List<String>, rows: List<SyncedRow>): Int =
        applyBatchReport(schemaSqls, rows).applied

    /** 启动恢复入口：若 FTS 库带有 dirty 标记，尝试重放待重建行并清理标记。 */
    fun recoverDirtyFts(): List<IndexFailure> {
        if (!isFts) return emptyList()
        val lock = pathLocks.computeIfAbsent(dbPath.toString()) { Any() }
        return synchronized(lock) {
            SqlcipherDb.open(dbPath, keyHex, registerTokenizer = isFts).use { db ->
                db.exec("PRAGMA journal_mode=WAL")
                db.beginImmediate()
                try {
                    ensureMetaTable(db)
                    ensureFtsSupport(db)
                    val errors = mutableListOf<IndexFailure>()
                    if (getMeta(db, FTS_DIRTY_KEY) == "1") {
                        retryPendingFts(db, errors)
                        if (errors.isEmpty()) {
                            deleteMeta(db, FTS_DIRTY_KEY)
                            log.info("启动时 FTS 重建完成: {}", dbPath.fileName)
                        } else {
                            setMeta(db, FTS_DIRTY_KEY, "1")
                        }
                    }
                    db.commit()
                    errors
                } catch (e: Exception) {
                    db.rollback()
                    throw e
                }
            }
        }
    }

    /** 按表角色选择处理器：FTS 库统一走 FTS handler，其他语义表走各自 handler。 */
    private fun applyRow(db: SqlcipherDb, row: SyncedRow, errors: MutableList<IndexFailure>) {
        val handler = semanticHandlers.firstOrNull { (matches, _) -> matches(row.tableName) }?.second
        if (handler != null) handler(db, row, errors) else writeRow(db, row)
    }

    /**
     * 补齐重建库缺失的索引。客户端 DDL 只带 CREATE TABLE,不带 CREATE INDEX,
     * 而写入路径按 server_id/local_id 逐行查找;缺索引时每行全表扫描,同步耗时随
     * 行数平方增长。消息分页仍用 sort_seq 表达式索引。
     */
    private fun ensureIndexes(db: SqlcipherDb) {
        val tables = runCatching {
            db.query(
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE '\\_%' ESCAPE '\\' AND name != '_sync_meta' AND sql NOT LIKE 'CREATE VIRTUAL TABLE%'"
            ).mapNotNull { it["name"] as? String }
        }.getOrDefault(emptyList())
        for (table in tables) {
            val cols = runCatching {
                db.query("PRAGMA table_info(${quote(table)})").mapNotNull { it["name"] as? String }
            }.getOrDefault(emptyList())
            if ("sort_seq" in cols && "create_time" in cols) {
                runCatching {
                    db.exec(
                        "CREATE INDEX IF NOT EXISTS ${quote("idx_${table}_sort")} ON ${quote(table)}" +
                            "(COALESCE(sort_seq, create_time * 1000))"
                    )
                }.onFailure { e -> log.warn("sort_seq 索引建立失败 {}: {}", table, e.message) }
            }
            for (column in listOf("server_id", "local_id", "username", "id")) {
                if (column !in cols) continue
                runCatching {
                    db.exec(
                        "CREATE INDEX IF NOT EXISTS ${quote("idx_${table}_$column")} " +
                            "ON ${quote(table)}(${quote(column)})"
                    )
                }.onFailure { e -> log.warn("$column 索引建立失败 {}: {}", table, e.message) }
            }
        }
    }

    private fun ensureMetaTable(db: SqlcipherDb) {
        db.exec("CREATE TABLE IF NOT EXISTS _sync_meta (key TEXT PRIMARY KEY, value TEXT)")
    }

    private fun querySyncedKeys(db: SqlcipherDb, keys: List<String>): MutableSet<String> {
        val result = HashSet<String>()
        if (keys.isEmpty()) return result
        keys.chunked(500).forEach { chunk ->
            val placeholders = chunk.joinToString(",") { "?" }
            db.query("SELECT key FROM _sync_meta WHERE key IN ($placeholders)", chunk).forEach { row ->
                (row["key"] as? String)?.let { result.add(it) }
            }
        }
        return result
    }

    /**
     * 统一写路径:
     * 1. `server_id` 已存在 → 更新该行(客户端删库重建后 local_id 会重号);
     * 2. 无 `server_id` 的表(contact/session/biz_info 等)按业务主键(`id` → `username`)更新,
     *    否则微信侧的备注改名、`delete_flag`、未读数这类 **原地 UPDATE 永远到不了服务器**
     *    ——rowid 水位只读新增行,读不到 UPDATE;
     * 3. 都不命中 → 插入;客户端 local_id 已被别的 server_id 占用时改用 MAX+1。
     */
    private fun writeRow(db: SqlcipherDb, row: SyncedRow) {
        upsertRow(db, row, preserveRowId = false, replace = false)
    }

    /** 通用 upsert；FTS 策略由 FTS handler 通过参数决定，writeRow 不再感知 isFts。 */
    private fun upsertRow(db: SqlcipherDb, row: SyncedRow, preserveRowId: Boolean, replace: Boolean) {
        val values = row.values
        if (values.isEmpty()) return
        val table = quote(row.tableName)
        val hasLocalId = "local_id" in values
        val serverId = (values["server_id"] as? Number)?.toLong()?.takeIf { it != 0L }

        if (serverId != null) {
            val existing = runCatching {
                db.queryOne("SELECT rowid AS rid FROM $table WHERE server_id = ? LIMIT 1", listOf(serverId))
            }.getOrNull()
            if (existing != null) {
                val rid = (existing["rid"] as? Number)?.toLong() ?: return
                val updateCols = values.keys.filter { it != "local_id" }
                if (updateCols.isEmpty()) return
                val sets = updateCols.joinToString(",") { "${quote(it)} = ?" }
                db.execute("UPDATE $table SET $sets WHERE rowid = ?", updateCols.map { values[it] } + rid)
                return
            }
        } else {
            val business = businessKeyOf(values)
            if (business != null) {
                val existing = runCatching {
                    db.queryOne(
                        "SELECT rowid AS rid FROM $table WHERE ${quote(business.first)} = ? LIMIT 1",
                        listOf(business.second),
                    )
                }.getOrNull()
                if (existing != null) {
                    val rid = (existing["rid"] as? Number)?.toLong() ?: return
                    val updateCols = values.keys.filter { it != business.first }
                    if (updateCols.isEmpty()) return
                    val sets = updateCols.joinToString(",") { "${quote(it)} = ?" }
                    db.execute("UPDATE $table SET $sets WHERE rowid = ?", updateCols.map { values[it] } + rid)
                    return
                }
            }
        }

        var localId = (values["local_id"] as? Number)?.toLong()
        if (hasLocalId && localId != null && localId > 0) {
            val conflict = runCatching {
                db.queryOne("SELECT 1 AS x FROM $table WHERE local_id = ? LIMIT 1", listOf(localId))
            }.getOrNull()
            if (conflict != null) localId = null
        }
        if (hasLocalId && localId == null) {
            localId = (db.queryOne("SELECT COALESCE(MAX(local_id),0)+1 AS id FROM $table")?.get("id") as? Number)?.toLong()
        }

        val insertValues = values.toMutableMap()
        if (hasLocalId && localId != null) insertValues["local_id"] = localId
        val cols = insertValues.keys.toMutableList()
        val params = cols.map { insertValues[it] }.toMutableList()
        if (preserveRowId && !hasLocalId && row.rowId > 0) {
            cols.add(0, "rowid")
            params.add(0, row.rowId)
        }
        val placeholders = cols.joinToString(",") { "?" }
        val verb = if (replace) "INSERT OR REPLACE INTO" else "INSERT INTO"
        db.execute(
            "$verb $table (${cols.joinToString(",") { quote(it) }}) VALUES ($placeholders)",
            params,
        )
    }

    /**
     * `_session_delete_info(session_id,start_local_id,end_local_id,db_time_stamp)`：
     * 微信删除会话内某区间的消息后，服务器同步删除对应 FTS 文档（虚拟表 + `_aux`，`_content` 由 FTS5 维护）。
     */
    private fun ensureFtsSupport(db: SqlcipherDb) {
        db.exec(
            "CREATE TABLE IF NOT EXISTS _wcs_fts_retry (" +
                "table_name TEXT NOT NULL, row_id INTEGER NOT NULL, payload TEXT NOT NULL, " +
                "PRIMARY KEY(table_name, row_id))"
        )
    }

    /** FTS 专属 handler：内容影子表写虚拟表，其余表保留客户端 rowid 并 INSERT OR REPLACE。 */
    private fun handleFtsRow(
        db: SqlcipherDb,
        row: SyncedRow,
        errors: MutableList<IndexFailure>,
        recordRetry: Boolean = true,
    ) {
        fun fail(message: String) {
            errors += IndexFailure(row.tableName, row.rowId, message)
            if (recordRetry) {
                runCatching { recordRetryRow(db, row) }
                    .onFailure { log.warn("FTS 重试入队失败 {}: {}", row.tableName, it.message) }
            }
        }

        if (ReplicaSchema.isContentShadowTable(row.tableName)) {
            indexFtsRow(db, row)?.let { fail(it) }
            return
        }
        try {
            upsertRow(db, row, preserveRowId = true, replace = true)
        } catch (e: Exception) {
            fail("FTS 表写入失败: ${e.message ?: e.javaClass.simpleName}")
            return
        }
        if (ReplicaSchema.isSessionDeleteInfoTable(row.tableName)) {
            applyFtsDeletion(db, row.values) { fail(it) }
        }
    }

    private fun recordRetryRow(db: SqlcipherDb, row: SyncedRow) {
        ensureFtsSupport(db)
        db.execute(
            "INSERT OR REPLACE INTO _wcs_fts_retry(table_name, row_id, payload) VALUES (?, ?, ?)",
            listOf(row.tableName, row.rowId, encodeValues(row.values)),
        )
    }

    private fun retryPendingFts(db: SqlcipherDb, errors: MutableList<IndexFailure>) {
        val pending = runCatching {
            db.query("SELECT table_name, row_id, payload FROM _wcs_fts_retry ORDER BY table_name, row_id")
        }.getOrElse { e ->
            errors += IndexFailure("_wcs_fts_retry", 0, "读取重试队列失败: ${e.message}")
            return
        }
        for (item in pending) {
            val table = item["table_name"] as? String ?: continue
            val rowId = (item["row_id"] as? Number)?.toLong() ?: continue
            val payload = item["payload"] as? String ?: continue
            val row = SyncedRow(table, rowId, decodeValues(payload))
            val before = errors.size
            handleFtsRow(db, row, errors, recordRetry = false)
            if (errors.size == before) {
                db.execute(
                    "DELETE FROM _wcs_fts_retry WHERE table_name = ? AND row_id = ?",
                    listOf(table, rowId),
                )
            }
        }
    }

    private fun encodeValues(values: Map<String, Any?>): String = buildJsonObject {
        for ((key, value) in values) {
            when (value) {
                null -> put(key, JsonNull)
                is ByteArray -> put(key, kotlinx.serialization.json.JsonPrimitive(Base64.getEncoder().encodeToString(value)))
                is Number -> put(key, kotlinx.serialization.json.JsonPrimitive(value))
                is Boolean -> put(key, kotlinx.serialization.json.JsonPrimitive(value))
                else -> put(key, kotlinx.serialization.json.JsonPrimitive(value.toString()))
            }
        }
    }.toString()

    private fun decodeValues(payload: String): Map<String, Any?> {
        val obj = runCatching { Json.parseToJsonElement(payload) as? JsonObject }.getOrNull() ?: return emptyMap()
        return obj.mapValues { (_, element) ->
            if (element is JsonNull) null else {
                val primitive = element.jsonPrimitive
                when {
                    primitive.isString -> primitive.content
                    primitive.booleanOrNull != null -> primitive.booleanOrNull
                    primitive.longOrNull != null -> primitive.longOrNull
                    else -> primitive.content
                }
            }
        }
    }

    /**
     * `_session_delete_info(session_id,start_local_id,end_local_id,db_time_stamp)`：
     * 微信删除会话内某区间的消息后，服务器同步删除对应 FTS 文档（虚拟表 + `_aux`）。
     */
    private fun applyFtsDeletion(db: SqlcipherDb, values: Map<String, Any?>, onFailure: (String) -> Unit) {
        val sessionId = (values["session_id"] as? Number)?.toLong() ?: return
        val start = (values["start_local_id"] as? Number)?.toLong() ?: return
        val end = (values["end_local_id"] as? Number)?.toLong() ?: return
        for (shard in 0 until ReplicaSchema.FTS_SHARD_COUNT) {
            val fts = ReplicaSchema.ftsTable(shard)
            val aux = ReplicaSchema.ftsAuxTable(shard)
            if (!tableExists(db, fts) || !tableExists(db, aux)) continue
            val ids = runCatching {
                db.query(
                    "SELECT rowid AS rid FROM ${quote(aux)} WHERE session_id = ? AND message_local_id BETWEEN ? AND ?",
                    listOf(sessionId, start, end),
                ).mapNotNull { (it["rid"] as? Number)?.toLong() }
            }.getOrElse { e ->
                onFailure("FTS 删除定位失败 $fts: ${e.message}")
                emptyList()
            }
            if (ids.isEmpty()) continue
            val placeholders = ids.joinToString(",") { "?" }
            runCatching {
                db.execute("DELETE FROM ${quote(fts)} WHERE rowid IN ($placeholders)", ids)
                db.execute("DELETE FROM ${quote(aux)} WHERE rowid IN ($placeholders)", ids)
            }.onFailure { e -> onFailure("FTS 删除失败 $fts: ${e.message}") }
        }
    }

    private fun tableExists(db: SqlcipherDb, table: String): Boolean =
        runCatching {
            db.queryOne("SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name = ?", listOf(table)) != null
        }.getOrDefault(false)

    /** 内容行 → 插入 FTS5 虚拟表；返回错误信息供上层记录与重试。 */
    private fun indexFtsRow(db: SqlcipherDb, row: SyncedRow): String? {
        val ftsTable = row.tableName.removeSuffix("_content")
        if (ftsTable == row.tableName) return "FTS 内容表缺少 _content 后缀"
        val columns = runCatching {
            db.query("PRAGMA table_info(${quote(ftsTable)})").mapNotNull { it["name"] as? String }
        }.getOrElse { e -> return "读取 FTS 虚拟表列失败: ${e.message}" }
        if (columns.isEmpty()) return "FTS 虚拟表不存在或缺少列: $ftsTable"
        val values = columns.mapIndexed { index, _ ->
            val raw = row.values["c$index"] ?: return@mapIndexed null
            if (raw is ByteArray) raw.toString(Charsets.UTF_8) else raw
        }
        if (values.firstOrNull() == null) return "FTS 内容行缺少 c0 列"
        val colList = columns.joinToString(",") { quote(it) }
        val placeholders = columns.joinToString(",") { "?" }
        return runCatching {
            db.execute("DELETE FROM ${quote(ftsTable)} WHERE rowid = ?", listOf(row.rowId))
            db.execute(
                "INSERT INTO ${quote(ftsTable)}(rowid, $colList) VALUES(?, $placeholders)",
                listOf(row.rowId) + values,
            )
            null
        }.getOrElse { e -> "FTS 索引写入失败 $ftsTable: ${e.message}" }
    }

    /** 归档行:先保留归档行,再对主表执行幂等删除。 */
    private fun handleArchiveRow(db: SqlcipherDb, row: SyncedRow) {
        writeRow(db, row)
        val sourceTable = ReplicaSchema.archiveSourceOf(row.tableName)
        if (sourceTable == row.tableName || sourceTable.isEmpty()) return
        val source = quote(sourceTable)
        val serverId = (row.values["server_id"] as? Number)?.toLong()?.takeIf { it != 0L }
        val sourceRowid = (row.values["_wcs_source_rowid"] as? Number)?.toLong()
        when {
            serverId != null -> db.execute("DELETE FROM $source WHERE server_id = ?", listOf(serverId))
            sourceRowid != null -> db.execute("DELETE FROM $source WHERE rowid = ?", listOf(sourceRowid))
        }
    }

    /** 朋友圈归档行:先保留归档行,再按 tid(回退源 rowid)对 SnsTimeLine 幂等删除。 */
    private fun handleSnsArchiveRow(db: SqlcipherDb, row: SyncedRow) {
        writeRow(db, row)
        val tid = (row.values["tid"] as? Number)?.toLong()
        val sourceRowid = (row.values["_wcs_source_rowid"] as? Number)?.toLong()
        when {
            tid != null -> db.execute("DELETE FROM ${quote(ReplicaSchema.SNS_SOURCE_TABLE)} WHERE tid = ?", listOf(tid))
            sourceRowid != null -> db.execute("DELETE FROM ${quote(ReplicaSchema.SNS_SOURCE_TABLE)} WHERE rowid = ?", listOf(sourceRowid))
        }
    }

    /**
     * 删除墓碑：客户端表的 `AFTER DELETE` 触发器把删除事件写成一行
     * `_wcs_tombstone(target, key_value, deleted_at)`。行级同步只读新增行，
     * 删除本身不可见，墓碑就是让删除走上同一条通道。
     *
     * 处理：先保留墓碑行（幂等依据），再按 target 白名单删掉目标表的对应行。
     * 乱序（先删后建再同步）可能误删刚重建的行，由客户端 30 分钟整表重读自愈。
     */
    private fun handleTombstone(db: SqlcipherDb, row: SyncedRow) {
        writeRow(db, row)
        val target = row.values["target"] as? String
        val keyValue = row.values["key_value"] as? String
        if (target.isNullOrEmpty() || keyValue.isNullOrEmpty()) return
        val (table, column) = ReplicaSchema.TOMBSTONE_TARGETS[target] ?: return
        if (!tableExists(db, table)) return
        db.execute("DELETE FROM ${quote(table)} WHERE ${quote(column)} = ?", listOf(keyValue))
    }

    private fun insertMeta(db: SqlcipherDb, key: String) {
        db.execute(
            "INSERT OR REPLACE INTO _sync_meta (key, value) VALUES (?, ?)",
            listOf(key, java.time.Instant.now().toString()),
        )
    }

    private fun getMeta(db: SqlcipherDb, key: String): String? =
        runCatching {
            db.queryOne("SELECT value FROM _sync_meta WHERE key = ?", listOf(key))?.get("value") as? String
        }.getOrNull()

    private fun setMeta(db: SqlcipherDb, key: String, value: String) {
        db.execute("INSERT OR REPLACE INTO _sync_meta (key, value) VALUES (?, ?)", listOf(key, value))
    }

    private fun deleteMeta(db: SqlcipherDb, key: String) {
        db.execute("DELETE FROM _sync_meta WHERE key = ?", listOf(key))
    }

    private fun quote(identifier: String): String =
        "\"" + identifier.replace("\"", "\"\"") + "\""

    /**
     * 无 `server_id` 的表用业务主键幂等：优先自增主键 `id`，其次 `username`
     * （contact / biz_info / SessionTable 都有其一）。
     */
    private fun businessKeyOf(values: Map<String, Any?>): Pair<String, Any?>? {
        val id = values["id"]
        if (id is Number) return "id" to id
        val username = values["username"]
        if (username is String && username.isNotEmpty()) return "username" to username
        return null
    }

    private fun isAlreadyExists(e: Throwable): Boolean =
        e.message?.contains("already exists", ignoreCase = true) == true ||
            e.message?.contains("duplicate column", ignoreCase = true) == true

    private fun metaKey(table: String, rowId: Long) = "row:$table:$rowId"

    companion object {
        private const val FTS_DIRTY_KEY = "fts:dirty"
        private val pathLocks = ConcurrentHashMap<String, Any>()

        /** isFts 由调用方（ReplicaStore）按库角色显式传入，写入端不再从路径猜。 */
        fun open(dbPath: Path, keyHex: String, isFts: Boolean = false): ReplicaDatabase =
            ReplicaDatabase(dbPath, keyHex, isFts)
    }
}
