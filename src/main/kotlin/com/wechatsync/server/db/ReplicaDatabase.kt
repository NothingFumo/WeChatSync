package com.wechatsync.server.db

import java.nio.file.Path
import java.sql.Connection
import java.sql.DriverManager
import java.sql.SQLException
import org.slf4j.LoggerFactory

/** 一行同步数据:表名 + SQLite rowid + 列值映射 */
data class SyncedRow(
    val tableName: String,
    val rowId: Long,
    val values: Map<String, Any?>,
)

/**
 * 单个微信数据库的重建副本(message_*.db 等)。
 *
 * 服务器不接触微信加密库:客户端读取 SQLCipher 明文行后经
 * POST /api/sync/database-changes 推送。本类:
 * 1. 首同步执行微信原始 DDL(schema),已存在对象幂等跳过;
 * 2. 每个请求一个事务:批量查 _sync_meta 水位 → 过滤已同步行 → upsert + 记录水位;
 * 3. upsert 用无 target 的 ON CONFLICT DO UPDATE(命中任意唯一约束即更新),
 *    微信表均有 INTEGER PRIMARY KEY/唯一键,语义为按主键更新。
 */
class ReplicaDatabase private constructor(
    val dbPath: Path,
) {
    private val log = LoggerFactory.getLogger("ReplicaDatabase")

    private fun connect(): Connection {
        dbPath.parent?.toFile()?.mkdirs()
        return DriverManager.getConnection("jdbc:sqlite:${dbPath.toAbsolutePath()}?busy_timeout=30000")
    }

    /**
     * 应用一批变更,返回实际写入行数。整个批次一个事务。
     * @param schemaSqls 微信原始 DDL(每次请求携带,幂等)
     * @param rows 待写入行
     */
    fun applyBatch(schemaSqls: List<String>, rows: List<SyncedRow>): Int {
        if (rows.isEmpty() && schemaSqls.isEmpty()) return 0
        // 同库串行化:避免并发写事务互相锁库(SQLITE_BUSY)
        val lock = pathLocks.computeIfAbsent(dbPath.toString()) { Any() }
        return synchronized(lock) {
            doApplyBatch(schemaSqls, rows)
        }
    }

    private fun doApplyBatch(schemaSqls: List<String>, rows: List<SyncedRow>): Int {
        return connect().use { conn ->
            conn.autoCommit = false
            try {
                ensureMetaTable(conn)
                for (sql in schemaSqls) {
                    runCatching { conn.createStatement().use { it.execute(sql) } }
                        .onFailure { e -> if (!isAlreadyExists(e)) log.warn("schema 跳过: {}", e.message) }
                }
                ensureSortSeqIndexes(conn)

                var applied = 0
                val seen = querySyncedKeys(conn, rows.map { metaKey(it.tableName, it.rowId) })
                for (row in rows) {
                    val key = metaKey(row.tableName, row.rowId)
                    if (!seen.add(key)) continue
                    upsertRow(conn, row)
                    insertMeta(conn, key)
                    applied++
                }
                conn.commit()
                applied
            } catch (e: Exception) {
                conn.rollback()
                throw e
            }
        }
    }

    /**
     * 为含 sort_seq 列的表补表达式索引(消息分页加速):
     * CREATE INDEX ... ON <table>(COALESCE(sort_seq, create_time * 1000))
     * 与 WebQueries 分页查询表达式完全一致,索引可直接命中。
     */
    private fun ensureSortSeqIndexes(conn: Connection) {
        val tables = mutableListOf<String>()
        conn.createStatement().use { st ->
            st.executeQuery(
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE '\\_%' ESCAPE '\\' AND name != '_sync_meta'"
            ).use { rs -> while (rs.next()) tables.add(rs.getString(1)) }
        }
        for (table in tables) {
            val cols = runCatching {
                conn.createStatement().use { st ->
                    st.executeQuery("PRAGMA table_info(\"$table\")").use { rs ->
                        val list = mutableListOf<String>()
                        while (rs.next()) list.add(rs.getString(2))
                        list
                    }
                }
            }.getOrDefault(emptyList())
            // 表达式索引需与查询 COALESCE(sort_seq, create_time * 1000) 完全一致:两列都必须存在
            if ("sort_seq" !in cols || "create_time" !in cols) continue
            runCatching {
                conn.createStatement().use {
                    it.execute("CREATE INDEX IF NOT EXISTS \"idx_${table}_sort\" ON \"$table\"(COALESCE(sort_seq, create_time * 1000))")
                }
            }.onFailure { e -> log.warn("sort_seq 索引建立失败 {}: {}", table, e.message) }
        }
    }

    private fun ensureMetaTable(conn: Connection) {
        conn.createStatement().use {
            it.execute("CREATE TABLE IF NOT EXISTS _sync_meta (key TEXT PRIMARY KEY, value TEXT)")
            runCatching { it.execute("PRAGMA journal_mode=WAL") }
        }
    }

    /** 查询已同步水位键,返回集合 */
    private fun querySyncedKeys(conn: Connection, keys: List<String>): MutableSet<String> {
        val result = HashSet<String>()
        if (keys.isEmpty()) return result
        // SQLite 变量上限 ~999,分块查询
        keys.chunked(500).forEach { chunk ->
            val placeholders = chunk.joinToString(",") { "?" }
            conn.prepareStatement("SELECT key FROM _sync_meta WHERE key IN ($placeholders)").use { ps ->
                chunk.forEachIndexed { i, k -> ps.setString(i + 1, k) }
                ps.executeQuery().use { rs ->
                    while (rs.next()) result.add(rs.getString(1))
                }
            }
        }
        return result
    }

    private fun upsertRow(conn: Connection, row: SyncedRow) {
        val values = row.values
        if (values.isEmpty()) {
            // 空 values 的占位行:仅记录水位,不写数据
            return
        }
        val cols = values.keys.toList()
        val placeholders = cols.joinToString(",") { "?" }
        val updates = cols.joinToString(",") { "${quote(it)} = excluded.${quote(it)}" }
        val sql = "INSERT INTO ${quote(row.tableName)} (${cols.joinToString(",") { quote(it) }}) " +
            "VALUES ($placeholders) ON CONFLICT DO UPDATE SET $updates"
        conn.prepareStatement(sql).use { ps ->
            cols.forEachIndexed { i, c -> ps.setObject(i + 1, values[c]) }
            ps.executeUpdate()
        }
    }

    private fun insertMeta(conn: Connection, key: String) {
        conn.prepareStatement("INSERT OR REPLACE INTO _sync_meta (key, value) VALUES (?, ?)").use { ps ->
            ps.setString(1, key)
            ps.setString(2, java.time.Instant.now().toString())
            ps.executeUpdate()
        }
    }

    private fun quote(identifier: String): String =
        "\"" + identifier.replace("\"", "\"\"") + "\""

    private fun isAlreadyExists(e: Throwable): Boolean =
        e is SQLException && (e.message?.contains("already exists", ignoreCase = true) == true ||
            e.message?.contains("duplicate column", ignoreCase = true) == true)

    private fun metaKey(table: String, rowId: Long) = "row:$table:$rowId"

    companion object {
        private val pathLocks = java.util.concurrent.ConcurrentHashMap<String, Any>()

        fun open(dbPath: Path): ReplicaDatabase = ReplicaDatabase(dbPath)
    }
}
