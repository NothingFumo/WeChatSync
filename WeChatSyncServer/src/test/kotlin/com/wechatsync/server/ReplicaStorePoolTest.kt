package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 只读句柄是跨请求复用的（打开一次 ≈ 一次页面解密，网页要跨 11 个 message_*.db 聚合）。
 * 复用必须不引入过期快照：同一句柄在后续写入之后仍要读到最新内容。
 */
class ReplicaStorePoolTest {

    private val wxid = "wxid_pool_test"
    private val key = "66".repeat(32)

    @Test
    fun `复用的只读句柄能看到后续写入`() {
        val layout = StorageLayout(Files.createTempDirectory("wcs-pool"))
        val dbRelative = "db_storage/message/message_0.db"
        val path = layout.resolveDbTarget(wxid, dbRelative)!!
        val schema = listOf("CREATE TABLE Msg_x(local_id INTEGER PRIMARY KEY, content TEXT)")

        ReplicaDatabase.open(path, key).applyBatch(
            schema,
            listOf(SyncedRow("Msg_x", 1, mapOf("local_id" to 1L, "content" to "first"))),
        )

        val store = ReplicaStore(layout) { key }
        val first = store.openRead(wxid, dbRelative)!!
        assertEquals(1L, count(first.query("SELECT COUNT(*) AS c FROM Msg_x")))
        first.close() // 池化句柄的 close 是归还，不是断开

        // 同一路径再开，应命中池内连接；随后又写入一行
        val reused = store.openRead(wxid, dbRelative)!!
        ReplicaDatabase.open(path, key).applyBatch(
            emptyList(),
            listOf(SyncedRow("Msg_x", 2, mapOf("local_id" to 2L, "content" to "second"))),
        )

        assertEquals(2L, count(reused.query("SELECT COUNT(*) AS c FROM Msg_x")), "复用句柄必须读到新写入")
        reused.close()
    }

    @Test
    fun `表索引把消息表定位到唯一库`() {
        val layout = StorageLayout(Files.createTempDirectory("wcs-index"))
        val dbRelative = "db_storage/message/message_3.db"
        val path = layout.resolveDbTarget(wxid, dbRelative)!!

        ReplicaDatabase.open(path, key).applyBatch(
            listOf("CREATE TABLE Msg_target(local_id INTEGER PRIMARY KEY)"),
            listOf(SyncedRow("Msg_target", 1, mapOf("local_id" to 1L))),
        )

        val store = ReplicaStore(layout) { key }
        assertEquals(path, store.messageDbForTable(wxid, "Msg_target"))
        assertEquals(null, store.messageDbForTable(wxid, "Msg_missing"))
    }

    @Test
    fun `表名缓存随 schema_version 失效`() {
        val layout = StorageLayout(Files.createTempDirectory("wcs-schema-cache"))
        val dbRelative = "db_storage/message/message_7.db"
        val path = layout.resolveDbTarget(wxid, dbRelative)!!
        ReplicaDatabase.open(path, key).applyBatch(
            listOf("CREATE TABLE Msg_first(local_id INTEGER PRIMARY KEY)"),
            emptyList(),
        )

        val store = ReplicaStore(layout) { key }
        // 先查一个不存在的表：缓存里现在只有 Msg_first
        assertEquals(null, store.messageDbForTable(wxid, "Msg_later"))

        // 之后建表：schema_version 变化，缓存必须失效
        ReplicaDatabase.open(path, key).applyBatch(
            listOf("CREATE TABLE Msg_later(local_id INTEGER PRIMARY KEY)"),
            emptyList(),
        )
        assertEquals(path, store.messageDbForTable(wxid, "Msg_later"))
    }

    private fun count(rows: List<Map<String, Any?>>): Long =
        (rows.firstOrNull()?.get("c") as? Number)?.toLong() ?: -1L
}
