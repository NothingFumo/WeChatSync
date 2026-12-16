package com.wechatsync.server.db

import java.nio.file.Path
import java.util.concurrent.ConcurrentHashMap
import org.slf4j.LoggerFactory

/** 一行同步数据:表名 + SQLite rowid + 列值映射 */
data class SyncedRow(
    val tableName: String,
    val rowId: Long,
    val values: Map<String, Any?>,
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
    private val semanticHandlers: List<Pair<(String) -> Boolean, (SqlcipherDb, SyncedRow) -> Unit>> = listOf(
        Pair({ name -> ReplicaSchema.isArchiveTable(name) }, { db, row -> handleArchiveRow(db, row) }),
        Pair({ name -> name == ReplicaSchema.SNS_ARCHIVE_TABLE }, { db, row -> handleSnsArchiveRow(db, row) }),
        Pair({ name -> name == ReplicaSchema.TOMBSTONE_TABLE }, { db, row -> handleTombstone(db, row) }),
    )

    /**
     * 应用一批变更,返回实际写入行数。整个批次一个事务。
     * @param schemaSqls 微信原始 DDL(每次请求携带,幂等)
     * @param rows 待写入行
     */
    fun applyBatch(schemaSqls: List<String>, rows: List<SyncedRow>): Int {
        if (rows.isEmpty() && schemaSqls.isEmpty()) return 0
        val lock = pathLocks.computeIfAbsent(dbPath.toString()) { Any() }
        return synchronized(lock) {
            SqlcipherDb.open(dbPath, keyHex, registerTokenizer = isFts).use { db ->
                db.exec("PRAGMA journal_mode=WAL")
                db.beginImmediate()
                try {
                    ensureMetaTable(db)
                    for (sql in schemaSqls) {
                        try {
                            db.exec(sql)
                        } catch (e: SqlcipherException) {
                            if (!isAlreadyExists(e)) log.warn("schema 跳过: {}", e.message)
                        }
                    }
                    ensureIndexes(db)

                    var applied = 0
                    val seen = querySyncedKeys(db, rows.map { metaKey(it.tableName, it.rowId) })
                    for (row in rows) {
                        val key = metaKey(row.tableName, row.rowId)
                        // 只有"writeRow 无法按键幂等"的行才需要 (表,rowid) 逐行去重：
                        //  - 避免有主键的表被这条永久去重挡住（否则原地 UPDATE 一条也传不过来）；
                        //  - 同时避免给百万级消息行各写一条 _sync_meta（表无修剪，会无限膨胀）。
                        val serverId = (row.values["server_id"] as? Number)?.toLong()?.takeIf { it != 0L }
                        val idempotentByKey = serverId != null || businessKeyOf(row.values) != null
                        if (!idempotentByKey && !seen.add(key)) continue
                        applyRow(db, row)
                        // 消息行（带 server_id）靠 server_id upsert 幂等，不再逐行记 meta
                        if (!idempotentByKey) insertMeta(db, key)
                        applied++
                    }
                    db.commit()
                    applied
                } catch (e: Exception) {
                    db.rollback()
                    throw e
                }
            }
        }
    }

    /** 按表角色选择处理器：语义表走各自 handler，普通表走统一写路径。 */
    private fun applyRow(db: SqlcipherDb, row: SyncedRow) {
        val handler = semanticHandlers.firstOrNull { (matches, _) -> matches(row.tableName) }?.second
        if (handler != null) handler(db, row) else writeRow(db, row)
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
        val values = row.values
        if (values.isEmpty()) return
        if (isFts && ReplicaSchema.isContentShadowTable(row.tableName)) {
            // _content 是 FTS5 内部影子表：只写虚拟表，由 FTS5 维护内容与索引
            indexFtsRow(db, row)
            return
        }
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
        if (isFts && !hasLocalId && row.rowId > 0) {
            // FTS 库的普通表(name2id/_aux/range)以 rowid 关联，必须保留客户端 rowid
            cols.add(0, "rowid")
            params.add(0, row.rowId)
        }
        val placeholders = cols.joinToString(",") { "?" }
        val verb = if (isFts) "INSERT OR REPLACE INTO" else "INSERT INTO"
        db.execute(
            "$verb $table (${cols.joinToString(",") { quote(it) }}) VALUES ($placeholders)",
            params,
        )
        if (isFts && ReplicaSchema.isContentShadowTable(row.tableName)) {
            indexFtsRow(db, row)
        }
        if (isFts && ReplicaSchema.isSessionDeleteInfoTable(row.tableName)) {
            applyFtsDeletion(db, values)
        }
    }

    /**
     * `_session_delete_info(session_id,start_local_id,end_local_id,db_time_stamp)`：
     * 微信删除会话内某区间的消息后，服务器同步删除对应 FTS 文档（虚拟表 + `_aux`，`_content` 由 FTS5 维护）。
     */
    private fun applyFtsDeletion(db: SqlcipherDb, values: Map<String, Any?>) {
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
            }.getOrDefault(emptyList())
            if (ids.isEmpty()) continue
            val placeholders = ids.joinToString(",") { "?" }
            runCatching {
                db.execute("DELETE FROM ${quote(fts)} WHERE rowid IN ($placeholders)", ids)
                db.execute("DELETE FROM ${quote(aux)} WHERE rowid IN ($placeholders)", ids)
            }.onFailure { e -> log.warn("FTS 删除失败 {}: {}", fts, e.message) }
        }
    }

    private fun tableExists(db: SqlcipherDb, table: String): Boolean =
        runCatching {
            db.queryOne("SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name = ?", listOf(table)) != null
        }.getOrDefault(false)

    /** 内容行 → 插入 FTS5 虚拟表（FTS5 自动维护 _content/_data/_idx 影子表）。 */
    private fun indexFtsRow(db: SqlcipherDb, row: SyncedRow) {
        val ftsTable = row.tableName.removeSuffix("_content")
        if (ftsTable == row.tableName) return
        val columns = runCatching {
            db.query("PRAGMA table_info(${quote(ftsTable)})").mapNotNull { it["name"] as? String }
        }.getOrDefault(emptyList())
        if (columns.isEmpty()) return
        val values = columns.mapIndexed { index, _ ->
            val raw = row.values["c$index"] ?: return@mapIndexed null
            if (raw is ByteArray) raw.toString(Charsets.UTF_8) else raw
        }
        if (values.firstOrNull() == null) return
        val colList = columns.joinToString(",") { quote(it) }
        val placeholders = columns.joinToString(",") { "?" }
        runCatching {
            db.execute("DELETE FROM ${quote(ftsTable)} WHERE rowid = ?", listOf(row.rowId))
            db.execute(
                "INSERT INTO ${quote(ftsTable)}(rowid, $colList) VALUES(?, $placeholders)",
                listOf(row.rowId) + values,
            )
        }.onFailure { e -> log.warn("FTS 索引写入失败 {}: {}", ftsTable, e.message) }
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
        private val pathLocks = ConcurrentHashMap<String, Any>()

        /** isFts 由调用方（ReplicaStore）按库角色显式传入，写入端不再从路径猜。 */
        fun open(dbPath: Path, keyHex: String, isFts: Boolean = false): ReplicaDatabase =
            ReplicaDatabase(dbPath, keyHex, isFts)
    }
}
