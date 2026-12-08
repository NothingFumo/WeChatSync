package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SqlcipherDb
import com.wechatsync.server.db.SyncedRow
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 删除墓碑：客户端 `AFTER DELETE` 触发器把删除写成一行
 * `_wcs_tombstone(target, key_value, deleted_at)`，服务端按 target 白名单删掉目标行。
 *
 * 没有墓碑时，删除不会产生任何新行，rowid 水位读不到，服务端会永远留着已删除的会话/联系人。
 */
class TombstoneTest {

    private val key = "99".repeat(32)

    private val schema = listOf(
        "CREATE TABLE SessionTable(username TEXT PRIMARY KEY, unread_count INTEGER, summary TEXT)",
        "CREATE TABLE contact(id INTEGER PRIMARY KEY, username TEXT, nick_name TEXT, delete_flag INTEGER)",
        "CREATE TABLE _wcs_tombstone(seq INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "target TEXT NOT NULL, key_value TEXT NOT NULL, deleted_at INTEGER NOT NULL)",
    )

    @Test
    fun `会话墓碑删掉对应会话并保留墓碑行`() {
        val database = open("session.db")
        database.applyBatch(
            schema,
            listOf(
                SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to "")),
                SyncedRow("SessionTable", 2, mapOf("username" to "wxid_b", "unread_count" to 0L, "summary" to "")),
            ),
        )
        assertEquals(2L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"))

        tombstone(database, target = "session", keyValue = "wxid_a")

        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"), "只删被墓碑标记的会话")
        assertEquals("wxid_b", string(database, "SELECT username FROM SessionTable"))
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone"), "墓碑行本身要保留")
    }

    @Test
    fun `联系人墓碑删掉对应联系人`() {
        val database = open("contact.db")
        database.applyBatch(
            schema,
            listOf(
                SyncedRow("contact", 1, mapOf("id" to 1L, "username" to "wxid_a", "nick_name" to "A", "delete_flag" to 0L)),
                SyncedRow("contact", 2, mapOf("id" to 2L, "username" to "wxid_b", "nick_name" to "B", "delete_flag" to 0L)),
            ),
        )
        assertEquals(2L, count(database, "SELECT COUNT(*) AS c FROM contact"))

        tombstone(database, target = "contact", keyValue = "wxid_a")

        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM contact"))
        assertEquals("wxid_b", string(database, "SELECT username FROM contact"))
    }

    @Test
    fun `墓碑重复到达保持幂等`() {
        val database = open("session.db")
        database.applyBatch(
            schema,
            listOf(SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to ""))),
        )
        repeat(2) {
            database.applyBatch(
                emptyList(),
                listOf(SyncedRow("_wcs_tombstone", 1, mapOf(
                    "target" to "session", "key_value" to "wxid_a", "deleted_at" to 1_700_000_000L,
                ))),
            )
        }
        assertEquals(0L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"))
        // 同一行重放按 rowid 去重，不会重复插入墓碑
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone"))
    }

    @Test
    fun `未知 target 不删除任何表`() {
        val database = open("session.db")
        database.applyBatch(
            schema,
            listOf(SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to ""))),
        )
        tombstone(database, target = "sqlite_master", keyValue = "SessionTable")

        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM SessionTable"), "白名单外的 target 不生效")
        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone"))
    }

    @Test
    fun `目标表不存在的库不因墓碑报错`() {
        val database = ReplicaDatabase.open(
            Files.createTempDirectory("wcs-tombstone").resolve("misc.db"),
            key,
        )
        database.applyBatch(
            listOf("CREATE TABLE _wcs_tombstone(seq INTEGER PRIMARY KEY AUTOINCREMENT, " +
                "target TEXT NOT NULL, key_value TEXT NOT NULL, deleted_at INTEGER NOT NULL)"),
            emptyList(),
        )
        tombstone(database, target = "session", keyValue = "wxid_a")

        assertEquals(1L, count(database, "SELECT COUNT(*) AS c FROM _wcs_tombstone"))
    }

    private fun tombstone(database: ReplicaDatabase, target: String, keyValue: String) {
        database.applyBatch(
            emptyList(),
            listOf(SyncedRow("_wcs_tombstone", 1, mapOf(
                "target" to target, "key_value" to keyValue, "deleted_at" to 1_700_000_000L,
            ))),
        )
    }

    private fun open(name: String): ReplicaDatabase =
        ReplicaDatabase.open(Files.createTempDirectory("wcs-tombstone").resolve(name), key)

    private fun count(database: ReplicaDatabase, sql: String): Long =
        SqlcipherDb.open(database.dbPath, key).use { conn ->
            (conn.queryOne(sql)?.values?.firstOrNull() as? Number)?.toLong() ?: -1L
        }

    private fun string(database: ReplicaDatabase, sql: String): String? =
        SqlcipherDb.open(database.dbPath, key).use { conn ->
            conn.queryOne(sql)?.values?.firstOrNull() as? String
        }
}
