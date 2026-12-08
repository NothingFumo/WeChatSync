package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SyncedRow
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 无 `server_id` 的表（contact / session / biz_info）必须按业务主键幂等：
 * 微信侧改备注、置 delete_flag、更新未读数都是**原地 UPDATE**，rowid 水位读不到，
 * 只能靠客户端定期重读整表 + 服务端按主键 upsert 才能把变化搬到服务器。
 */
class ReplicaUpsertTest {

    private val key = "77".repeat(32)

    @Test
    fun `自增主键表按 id 更新而不是重复插入`() {
        val database = open("contact.db")
        val schema = listOf(
            "CREATE TABLE contact(id INTEGER PRIMARY KEY, username TEXT, nick_name TEXT, delete_flag INTEGER)",
        )
        database.applyBatch(
            schema,
            listOf(
                SyncedRow("contact", 1, mapOf("id" to 1L, "username" to "wxid_a", "nick_name" to "曾用名", "delete_flag" to 0L)),
                SyncedRow("contact", 2, mapOf("id" to 2L, "username" to "wxid_b", "nick_name" to "乙", "delete_flag" to 0L)),
            ),
        )

        // 客户端重读同一批行，但备注与删除标记已变
        val applied = database.applyBatch(
            emptyList(),
            listOf(
                SyncedRow("contact", 1, mapOf("id" to 1L, "username" to "wxid_a", "nick_name" to "新名", "delete_flag" to 1L)),
            ),
        )

        assertEquals(1, applied, "更新应计入 applied")
        assertEquals(2L, queryLong(database, "SELECT COUNT(*) AS c FROM contact"), "不应因为重读而多出一行")
        assertEquals("新名", queryString(database, "SELECT nick_name FROM contact WHERE id = 1"))
        assertEquals(1L, queryLong(database, "SELECT delete_flag FROM contact WHERE id = 1"))
    }

    @Test
    fun `无 id 的表按 username 更新`() {
        val database = open("session.db")
        database.applyBatch(
            listOf("CREATE TABLE SessionTable(username TEXT PRIMARY KEY, unread_count INTEGER, summary TEXT)"),
            listOf(SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 0L, "summary" to ""))),
        )

        database.applyBatch(
            emptyList(),
            listOf(SyncedRow("SessionTable", 1, mapOf("username" to "wxid_a", "unread_count" to 5L, "summary" to "新消息"))),
        )

        assertEquals(1L, queryLong(database, "SELECT COUNT(*) AS c FROM SessionTable"), "按 username 幂等，不应重复")
        assertEquals(5L, queryLong(database, "SELECT unread_count FROM SessionTable WHERE username = 'wxid_a'"))
        assertEquals("新消息", queryString(database, "SELECT summary FROM SessionTable WHERE username = 'wxid_a'"))
    }

    @Test
    fun `无主键的表仍按 rowid 去重以保持重放幂等`() {
        val database = open("misc.db")
        val schema = listOf("CREATE TABLE blob_store(payload TEXT)")
        val rows = listOf(SyncedRow("blob_store", 1, mapOf("payload" to "x")))

        assertEquals(1, database.applyBatch(schema, rows))
        assertEquals(0, database.applyBatch(emptyList(), rows), "同 rowid 重放应跳过")
        assertEquals(1L, queryLong(database, "SELECT COUNT(*) AS c FROM blob_store"))
    }

    @Test
    fun `带 server_id 的消息行不再逐行写 _sync_meta`() {
        val database = open("message_0.db")
        val schema = listOf(
            "CREATE TABLE Msg_x(local_id INTEGER PRIMARY KEY, server_id INTEGER, content TEXT)",
        )
        val rows = listOf(SyncedRow("Msg_x", 1, mapOf("local_id" to 1L, "server_id" to 9001L, "content" to "hi")))

        assertEquals(1, database.applyBatch(schema, rows))
        // 重放：靠 server_id upsert 幂等，不会重复插入
        assertEquals(1, database.applyBatch(emptyList(), rows))
        assertEquals(1L, queryLong(database, "SELECT COUNT(*) AS c FROM Msg_x"), "重放不应重复插入")
        assertEquals(0L, queryLong(database, "SELECT COUNT(*) AS c FROM _sync_meta"), "消息行不应占用 _sync_meta")
    }

    private fun open(name: String): ReplicaDatabase =
        ReplicaDatabase.open(Files.createTempDirectory("wcs-upsert").resolve(name), key)

    private fun queryLong(database: ReplicaDatabase, sql: String): Long =
        com.wechatsync.server.db.SqlcipherDb.open(database.dbPath, key).use { conn ->
            (conn.queryOne(sql)?.values?.firstOrNull() as? Number)?.toLong() ?: -1L
        }

    private fun queryString(database: ReplicaDatabase, sql: String): String? =
        com.wechatsync.server.db.SqlcipherDb.open(database.dbPath, key).use { conn ->
            conn.queryOne(sql)?.values?.firstOrNull() as? String
        }
}
