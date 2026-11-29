package com.wechatsync.server.db

import com.sun.jna.Pointer
import com.sun.jna.ptr.PointerByReference
import java.nio.file.Files
import java.nio.file.Path

/**
 * 单个 SQLCipher 库的连接（读写/只读）。
 *
 * - 打开后立即应用 32 字节裸 dbKey（与微信库参数一致）；
 * - 需要 FTS 虚拟表时传 registerTokenizer=true（调用 wcs_mmfts_register）；
 * - 所有 SQL 均参数化绑定；查询结果按列名返回 Map。
 */
class SqlcipherDb private constructor(
    val path: Path,
    private val db: Pointer,
) : AutoCloseable {

    private val lib get() = SqlcipherNative.library

    fun exec(sql: String) {
        val sqlMem = SqlcipherNative.utf8z(sql)
        val rc = lib.sqlite3_exec(db, sqlMem, null, null, null)
        if (rc != SqlcipherNative.OK) throw error(rc)
    }

    fun beginImmediate() = exec("BEGIN IMMEDIATE")

    fun commit() = exec("COMMIT")

    fun rollback() = runCatching { exec("ROLLBACK") }

    /** 执行单条写语句，返回 changes。 */
    fun execute(sql: String, params: List<Any?> = emptyList()): Int {
        val stmt = prepare(sql)
        try {
            bind(stmt, params)
            val rc = lib.sqlite3_step(stmt)
            if (rc != SqlcipherNative.DONE && rc != SqlcipherNative.ROW) throw error(rc)
            return lib.sqlite3_changes(db)
        } finally {
            lib.sqlite3_finalize(stmt)
        }
    }

    /** 查询多行。 */
    fun query(sql: String, params: List<Any?> = emptyList()): List<Map<String, Any?>> {
        val stmt = prepare(sql)
        try {
            bind(stmt, params)
            val rows = ArrayList<Map<String, Any?>>()
            while (true) {
                val rc = lib.sqlite3_step(stmt)
                if (rc == SqlcipherNative.ROW) {
                    rows.add(readRow(stmt))
                } else if (rc == SqlcipherNative.DONE) {
                    break
                } else {
                    throw error(rc)
                }
            }
            return rows
        } finally {
            lib.sqlite3_finalize(stmt)
        }
    }

    fun queryOne(sql: String, params: List<Any?> = emptyList()): Map<String, Any?>? =
        query(sql, params).firstOrNull()

    override fun close() {
        lib.sqlite3_close_v2(db)
    }

    private fun prepare(sql: String): Pointer {
        val mem = SqlcipherNative.utf8z(sql)
        val stmt = PointerByReference()
        val rc = lib.sqlite3_prepare_v2(db, mem, -1, stmt, null)
        if (rc != SqlcipherNative.OK) throw error(rc)
        return stmt.value ?: throw SqlcipherException("prepare 返回空语句", rc)
    }

    private fun bind(stmt: Pointer, params: List<Any?>) {
        params.forEachIndexed { index, value ->
            val i = index + 1
            val rc = when (value) {
                null -> lib.sqlite3_bind_null(stmt, i)
                is Int -> lib.sqlite3_bind_int64(stmt, i, value.toLong())
                is Long -> lib.sqlite3_bind_int64(stmt, i, value)
                is Boolean -> lib.sqlite3_bind_int64(stmt, i, if (value) 1L else 0L)
                is Double -> lib.sqlite3_bind_double(stmt, i, value)
                is Float -> lib.sqlite3_bind_double(stmt, i, value.toDouble())
                is ByteArray -> {
                    val mem = SqlcipherNative.bytes(value)
                    lib.sqlite3_bind_blob(stmt, i, mem, value.size, SqlcipherNative.SQLITE_TRANSIENT)
                }
                else -> {
                    val bytes = value.toString().toByteArray(Charsets.UTF_8)
                    val mem = SqlcipherNative.bytes(bytes)
                    lib.sqlite3_bind_text(stmt, i, mem, bytes.size, SqlcipherNative.SQLITE_TRANSIENT)
                }
            }
            if (rc != SqlcipherNative.OK) throw error(rc)
        }
    }

    private fun readRow(stmt: Pointer): Map<String, Any?> {
        val count = lib.sqlite3_column_count(stmt)
        val row = LinkedHashMap<String, Any?>(count)
        for (i in 0 until count) {
            val name = SqlcipherNative.pointerString(lib.sqlite3_column_name(stmt, i))
            row[name] = when (lib.sqlite3_column_type(stmt, i)) {
                SqlcipherNative.TYPE_INTEGER -> lib.sqlite3_column_int64(stmt, i)
                SqlcipherNative.TYPE_FLOAT -> lib.sqlite3_column_double(stmt, i)
                SqlcipherNative.TYPE_TEXT -> SqlcipherNative.pointerString(lib.sqlite3_column_text(stmt, i))
                SqlcipherNative.TYPE_BLOB -> {
                    val n = lib.sqlite3_column_bytes(stmt, i)
                    val p = lib.sqlite3_column_blob(stmt, i)
                    if (n == 0) ByteArray(0) else p.getByteArray(0, n)
                }
                else -> null
            }
        }
        return row
    }

    private fun error(rc: Int): SqlcipherException {
        val message = runCatching { SqlcipherNative.pointerString(lib.sqlite3_errmsg(db)) }.getOrDefault("unknown")
        return SqlcipherException("$message (${path.fileName})", rc)
    }

    companion object {
        fun open(
            path: Path,
            keyHex: String,
            readOnly: Boolean = false,
            registerTokenizer: Boolean = false,
            busyTimeoutMs: Int = 30_000,
        ): SqlcipherDb {
            val key = decodeKey(keyHex)
            path.parent?.let { Files.createDirectories(it) }
            val flags = if (readOnly) {
                SqlcipherNative.SQLITE_OPEN_READONLY
            } else {
                SqlcipherNative.SQLITE_OPEN_READWRITE or SqlcipherNative.SQLITE_OPEN_CREATE
            }
            val dbRef = PointerByReference()
            val pathMem = SqlcipherNative.utf8z(path.toAbsolutePath().toString())
            var rc = SqlcipherNative.library.sqlite3_open_v2(pathMem, dbRef, flags, null)
            val db = dbRef.value ?: throw SqlcipherException("打开失败: $path", rc)
            if (rc != SqlcipherNative.OK) {
                SqlcipherNative.library.sqlite3_close_v2(db)
                throw SqlcipherException("打开失败: $path", rc)
            }
            val keyMem = SqlcipherNative.bytes(key)
            rc = SqlcipherNative.library.sqlite3_key(db, keyMem, key.size)
            if (rc != SqlcipherNative.OK) {
                SqlcipherNative.library.sqlite3_close_v2(db)
                throw SqlcipherException("密钥应用失败: $path", rc)
            }
            SqlcipherNative.library.sqlite3_busy_timeout(db, busyTimeoutMs)
            if (registerTokenizer) {
                val tokenizerRc = SqlcipherNative.library.wcs_mmfts_register(db)
                if (tokenizerRc != 0) {
                    SqlcipherNative.library.sqlite3_close_v2(db)
                    throw SqlcipherException("MMFtsTokenizer 注册失败: $path", tokenizerRc)
                }
            }
            return SqlcipherDb(path, db)
        }

        private fun decodeKey(keyHex: String): ByteArray {
            val clean = keyHex.trim().removePrefix("0x").removePrefix("0X")
            require(clean.length == 64) { "dbKey 必须是 32 字节 hex（64 字符）" }
            return ByteArray(32) { i -> clean.substring(i * 2, i * 2 + 2).toInt(16).toByte() }
        }
    }
}
