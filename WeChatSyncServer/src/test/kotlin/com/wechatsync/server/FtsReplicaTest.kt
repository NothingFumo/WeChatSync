package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SqlcipherDb
import com.wechatsync.server.db.SyncedRow
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/** 服务器不复制客户端 FTS 索引块，而是按内容表重建 FTS5 索引。 */
class FtsReplicaTest {

    @Test
    fun `内容表写入后重建索引并可 MATCH`() {
        val dbPath = Files.createTempDirectory("wcs-fts").resolve("message_fts.db.sqlite")
        val key = "77".repeat(32)
        val schema = listOf(
            "CREATE VIRTUAL TABLE message_fts_v4_0 USING fts5(tokenize = 'MMFtsTokenizer disable_pinyin', " +
                "acontent, message_local_id UNINDEXED, sort_seq UNINDEXED, local_type UNINDEXED, " +
                "session_id UNINDEXED, sender_id UNINDEXED, create_time UNINDEXED)",
            "CREATE TABLE message_fts_v4_0_content(id INTEGER PRIMARY KEY, c0, c1, c2, c3, c4, c5, c6)",
            "CREATE TABLE message_fts_v4_aux_0(message_local_id INTEGER, sort_seq INTEGER, session_id INTEGER, " +
                "CONSTRAINT pk PRIMARY KEY(session_id, message_local_id, sort_seq))",
        )
        val rows = listOf(
            SyncedRow("message_fts_v4_0_content", 1, mapOf("id" to 1L, "c0" to "hello world")),
            SyncedRow("message_fts_v4_aux_0", 1, mapOf("session_id" to 1L, "sort_seq" to 100L, "message_local_id" to 1L)),
        )
        assertEquals(2, ReplicaDatabase.open(dbPath, key, isFts = true).applyBatch(schema, rows))

        SqlcipherDb.open(dbPath, key, registerTokenizer = true).use { db ->
            val hits = db.query(
                "SELECT rowid AS rid FROM message_fts_v4_0 WHERE message_fts_v4_0 MATCH ?",
                listOf("hello"),
            )
            assertEquals(1, hits.size)
            assertEquals(1L, hits[0]["rid"])
        }
    }
}
