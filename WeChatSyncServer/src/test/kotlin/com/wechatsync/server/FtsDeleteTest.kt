package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SqlcipherDb
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/** FTS 删除区间：_session_delete_info 到达后删除对应索引与 aux 行。 */
class FtsDeleteTest {

    private val wxid = "wxid_fts_del"
    private val key = "99".repeat(32)

    private fun seed(layout: StorageLayout) {
        val ftsPath = layout.resolveDbTarget(wxid, "db_storage/message/message_fts.db")!!
        val schema = listOf(
            "CREATE VIRTUAL TABLE message_fts_v4_0 USING fts5(tokenize = 'MMFtsTokenizer disable_pinyin', " +
                "acontent, message_local_id UNINDEXED, sort_seq UNINDEXED, local_type UNINDEXED, " +
                "session_id UNINDEXED, sender_id UNINDEXED, create_time UNINDEXED)",
            "CREATE TABLE message_fts_v4_aux_0(message_local_id INTEGER, sort_seq INTEGER, session_id INTEGER, " +
                "CONSTRAINT pk PRIMARY KEY(session_id, message_local_id, sort_seq))",
            "CREATE TABLE message_fts_v4_session_delete_info(session_id INTEGER, start_local_id INTEGER, " +
                "end_local_id INTEGER, db_time_stamp INTEGER, CONSTRAINT pk PRIMARY KEY(session_id, db_time_stamp))",
        )
        fun content(id: Long, text: String) = SyncedRow("message_fts_v4_0_content", id, mapOf("c0" to text))
        fun aux(id: Long) = SyncedRow(
            "message_fts_v4_aux_0", id,
            mapOf("session_id" to 1L, "message_local_id" to id, "sort_seq" to (100L + id)),
        )
        ReplicaDatabase.open(ftsPath, key, isFts = true).applyBatch(
            schema,
            listOf(content(1, "hello one"), aux(1), content(2, "hello two"), aux(2)),
        )
    }

    private fun counts(ftsPath: java.nio.file.Path): Pair<Int, Int> =
        SqlcipherDb.open(ftsPath, key, registerTokenizer = true).use { db ->
            val aux = db.query("SELECT rowid AS rid FROM message_fts_v4_aux_0").size
            val fts = db.query("SELECT rowid AS rid FROM message_fts_v4_0").size
            aux to fts
        }

    @Test
    fun `删除区间后索引与辅助行同步删除`() {
        val layout = StorageLayout(Files.createTempDirectory("wcs-fts-del"))
        val keysDir = layout.keysDir(wxid)
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")
        seed(layout)
        val ftsPath = layout.resolveDbTarget(wxid, "db_storage/message/message_fts.db")!!
        assertEquals(2 to 2, counts(ftsPath))

        ReplicaDatabase.open(ftsPath, key, isFts = true).applyBatch(
            emptyList(),
            listOf(
                SyncedRow(
                    "message_fts_v4_session_delete_info", 1,
                    mapOf("session_id" to 1L, "start_local_id" to 1L, "end_local_id" to 1L, "db_time_stamp" to 1L),
                )
            ),
        )

        assertEquals(1 to 1, counts(ftsPath))
    }
}
