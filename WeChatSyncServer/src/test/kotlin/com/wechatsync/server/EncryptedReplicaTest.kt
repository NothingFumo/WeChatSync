package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SqlcipherDb
import com.wechatsync.server.db.SyncedRow
import java.nio.file.Files
import java.nio.file.Path
import java.sql.DriverManager
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertNotNull

class EncryptedReplicaTest {
    private val key = "11".repeat(32)

    private fun newDb(): Path =
        Files.createTempDirectory("wcs-replica").resolve("message_0.db.sqlite")

    private val schema = listOf(
        "CREATE TABLE Msg_x(local_id INTEGER PRIMARY KEY AUTOINCREMENT, server_id INTEGER, " +
            "local_type INTEGER, create_time INTEGER, message_content TEXT, WCDB_CT_message_content INTEGER)",
        "CREATE TABLE _wcs_anti_revoke_archive_Msg_x(local_id INTEGER, server_id INTEGER, " +
            "local_type INTEGER, create_time INTEGER, message_content TEXT, " +
            "WCDB_CT_message_content INTEGER, _wcs_source_rowid INTEGER)",
    )

    @Test
    fun `加密写入并可读回`() {
        val path = newDb()
        val replica = ReplicaDatabase.open(path, key)
        val rows = listOf(
            SyncedRow(
                "Msg_x", 1, mapOf(
                    "local_id" to 1L, "server_id" to 42L, "local_type" to 1L,
                    "create_time" to 100L, "message_content" to "hello",
                    "WCDB_CT_message_content" to 0L,
                )
            )
        )
        assertEquals(1, replica.applyBatch(schema, rows))
        SqlcipherDb.open(path, key).use { db ->
            val row = assertNotNull(db.queryOne("SELECT local_id, server_id, message_content FROM Msg_x"))
            assertEquals(1L, row["local_id"])
            assertEquals("hello", row["message_content"])
        }
    }

    @Test
    fun `server_id 已存在时更新而非重复插入`() {
        val path = newDb()
        val replica = ReplicaDatabase.open(path, key)
        replica.applyBatch(
            schema,
            listOf(SyncedRow("Msg_x", 1, mapOf("local_id" to 1L, "server_id" to 42L, "message_content" to "old"))),
        )
        replica.applyBatch(
            schema,
            listOf(SyncedRow("Msg_x", 2, mapOf("local_id" to 2L, "server_id" to 42L, "message_content" to "new"))),
        )
        SqlcipherDb.open(path, key).use { db ->
            val rows = db.query("SELECT local_id, server_id, message_content FROM Msg_x")
            assertEquals(1, rows.size)
            assertEquals("new", rows[0]["message_content"])
        }
    }

    @Test
    fun `归档行删除主表原文`() {
        val path = newDb()
        val replica = ReplicaDatabase.open(path, key)
        replica.applyBatch(
            schema,
            listOf(SyncedRow("Msg_x", 1, mapOf("local_id" to 1L, "server_id" to 42L, "message_content" to "original"))),
        )
        replica.applyBatch(
            schema,
            listOf(
                SyncedRow(
                    "_wcs_anti_revoke_archive_Msg_x", 1, mapOf(
                        "local_id" to 1L, "server_id" to 42L, "message_content" to "original",
                        "_wcs_source_rowid" to 1L,
                    )
                )
            ),
        )
        SqlcipherDb.open(path, key).use { db ->
            assertEquals(0, db.query("SELECT 1 FROM Msg_x").size)
            assertEquals(1, db.query("SELECT 1 FROM _wcs_anti_revoke_archive_Msg_x").size)
        }
    }

    @Test
    fun `朋友圈归档行删除主表并保留归档`() {
        val path = newDb()
        val replica = ReplicaDatabase.open(path, key)
        val snsSchema = listOf(
            "CREATE TABLE SnsTimeLine(tid INTEGER PRIMARY KEY, user_name TEXT, content TEXT)",
            "CREATE TABLE _wcs_sns_timeline_archive(tid INTEGER, user_name TEXT, content TEXT, " +
                "_wcs_source_rowid INTEGER, _wcs_deleted_at INTEGER)",
        )
        replica.applyBatch(
            snsSchema,
            listOf(SyncedRow("SnsTimeLine", 1, mapOf("tid" to 100L, "user_name" to "wxid_a", "content" to "<TimelineObject/>"))),
        )
        replica.applyBatch(
            emptyList(),
            listOf(
                SyncedRow(
                    "_wcs_sns_timeline_archive", 1, mapOf(
                        "tid" to 100L, "user_name" to "wxid_a", "content" to "<TimelineObject/>",
                        "_wcs_source_rowid" to 1L, "_wcs_deleted_at" to 123L,
                    )
                )
            ),
        )
        SqlcipherDb.open(path, key).use { db ->
            assertEquals(0, db.query("SELECT 1 FROM SnsTimeLine").size)
            assertEquals(1, db.query("SELECT 1 FROM _wcs_sns_timeline_archive").size)
        }
    }

    @Test
    fun `明文 sqlite 无法读取加密库`() {
        val path = newDb()
        ReplicaDatabase.open(path, key).applyBatch(
            schema,
            listOf(SyncedRow("Msg_x", 1, mapOf("local_id" to 1L, "message_content" to "x"))),
        )
        assertFailsWith<Exception> {
            DriverManager.getConnection("jdbc:sqlite:${path.toAbsolutePath()}").use { c ->
                c.createStatement().use { st -> st.executeQuery("SELECT count(*) FROM Msg_x").close() }
            }
        }
    }
}
