package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SyncedRow
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 会话删除墓碑：客户端 `AFTER DELETE` 触发器把删除写成一行
 * `_wcs_tombstone_session(username, deleted_at)`，服务端据此删掉对应会话。
 *
 * 没有墓碑时，删除不会产生任何新行，rowid 水位读不到，服务端会永远留着已删会话。
 */
class SessionTombstoneTest {

    private val key = "99".repeat(32)

    private val schema = listOf(
        "CREATE TABLE SessionTable(username TEXT PRIMARY KEY, unread_count INTEGER, summary TEXT)",
        "CREATE TABLE _wcs_tombstone_session(seq INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "username TEXT NOT NULL, deleted_at INTEGER NOT NULL)",
    )

    @Test
    fun `墓碑到达后删除对应会话并保留墓碑行`() {
        val database = open()
        database.applyBatch(
            schema,
            listOf(
                SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to "")),
                SyncedRow("SessionTable", 2, mapOf("username" to "wxid_b", "unread_count" to 0L, "summary" to "")),
            ),
        )
        assertEquals(2L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"))

        database.applyBatch(
            emptyList(),
            listOf(SyncedRow("_wcs_tombstone_session", 1, mapOf("username" to "wxid_a", "deleted_at" to 1_700_000_000L))),
        )

        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"), "只删被墓碑标记的会话")
        assertEquals("wxid_b", string(database, "SELECT username FROM SessionTable"))
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone_session"), "墓碑行本身要保留")
    }

    @Test
    fun `墓碑重复到达保持幂等`() {
        val database = open()
        database.applyBatch(
            schema,
            listOf(SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to ""))),
        )
        val tombstone = listOf(
            SyncedRow("_wcs_tombstone_session", 1, mapOf("username" to "wxid_a", "deleted_at" to 1_700_000_000L)),
        )

        database.applyBatch(emptyList(), tombstone)
        database.applyBatch(emptyList(), tombstone)

        assertEquals(0L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"))
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone_session"), "同一会话不重复留墓碑")
    }

    @Test
    fun `未知会话的墓碑不报错`() {
        val database = open()
        database.applyBatch(schema, emptyList())
        database.applyBatch(
            emptyList(),
            listOf(SyncedRow("_wcs_tombstone_session", 1, mapOf("username" to "wxid_gone", "deleted_at" to 1L))),
        )
        assertEquals(0L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"))
    }

    @Test
    fun `没有 SessionTable 的库不因墓碑报错`() {
        val database = ReplicaDatabase.open(
            Files.createTempDirectory("wcs-tombstone").resolve("misc.db"),
            key,
        )
        database.applyBatch(
            listOf("CREATE TABLE _wcs_tombstone_session(seq INTEGER PRIMARY KEY AUTOINCREMENT, " +
                "username TEXT NOT NULL, deleted_at INTEGER NOT NULL)"),
            emptyList(),
        )
        database.applyBatch(
            emptyList(),
            listOf(SyncedRow("_wcs_tombstone_session", 1, mapOf("username" to "wxid_a", "deleted_at" to 1L))),
        )
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone_session"))
    }

    private fun open(): ReplicaDatabase =
        ReplicaDatabase.open(Files.createTempDirectory("wcs-tombstone").resolve("session.db"), key)

    private fun count(database: ReplicaDatabase, sql: String): Long =
        com.wechatsync.server.db.SqlcipherDb.open(database.dbPath, key).use { conn ->
            (conn.queryOne(sql)?.values?.firstOrNull() as? Number)?.toLong() ?: -1L
        }

    private fun string(database: ReplicaDatabase, sql: String): String? =
        com.wechatsync.server.db.SqlcipherDb.open(database.dbPath, key).use { conn ->
            conn.queryOne(sql)?.values?.firstOrNull() as? String
        }
}
