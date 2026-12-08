package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.web.KeyReader
import com.wechatsync.server.web.WebQueries
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/** FTS 行级内容 → 服务器重建索引 → 网页搜索回消息库取详情。 */
class FtsSearchTest {

    private val wxid = "wxid_fts_test"
    private val friend = "wxid_friend_fts"
    private val key = "88".repeat(32)

    private fun seed(): StorageLayout {
        val layout = StorageLayout(Files.createTempDirectory("wcs-fts-search"))
        val keysDir = layout.keysDir(wxid)
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")

        val ftsPath = layout.resolveDbTarget(wxid, "db_storage/message/message_fts.db")!!
        ReplicaDatabase.open(ftsPath, key).applyBatch(
            listOf(
                "CREATE VIRTUAL TABLE message_fts_v4_0 USING fts5(tokenize = 'MMFtsTokenizer disable_pinyin', " +
                    "acontent, message_local_id UNINDEXED, sort_seq UNINDEXED, local_type UNINDEXED, " +
                    "session_id UNINDEXED, sender_id UNINDEXED, create_time UNINDEXED)",
                "CREATE TABLE message_fts_v4_aux_0(message_local_id INTEGER, sort_seq INTEGER, session_id INTEGER, " +
                    "CONSTRAINT pk PRIMARY KEY(session_id, message_local_id, sort_seq))",
                "CREATE TABLE name2id(id INTEGER PRIMARY KEY, username TEXT)",
            ),
            listOf(
                SyncedRow("message_fts_v4_0_content", 1, mapOf("c0" to "hello world")),
                SyncedRow("message_fts_v4_aux_0", 1, mapOf("session_id" to 1L, "sort_seq" to 100L, "message_local_id" to 1L)),
                SyncedRow("name2id", 1, mapOf("id" to 1L, "username" to friend)),
            ),
        )

        val table = "Msg_" + md5(friend)
        val msgPath = layout.resolveDbTarget(wxid, "db_storage/message/message_0.db")!!
        ReplicaDatabase.open(msgPath, key).applyBatch(
            listOf(
                "CREATE TABLE \"$table\" (local_id INTEGER PRIMARY KEY, server_id INTEGER, local_type INTEGER, " +
                    "sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, message_content TEXT, " +
                    "WCDB_CT_message_content INTEGER)",
                "CREATE TABLE Name2Id (user_name TEXT PRIMARY KEY)",
            ),
            listOf(
                SyncedRow("Name2Id", 1, mapOf("user_name" to wxid)),
                SyncedRow(
                    table, 1, mapOf(
                        "local_id" to 1L, "server_id" to 9001L, "local_type" to 1L,
                        "sort_seq" to 100L, "real_sender_id" to 1L, "create_time" to 1788000000L,
                        "message_content" to "hi", "WCDB_CT_message_content" to 0L,
                    )
                ),
            ),
        )
        return layout
    }

    @Test
    fun `搜索命中并回查消息详情`() {
        val layout = seed()
        val page = WebQueries(layout, ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }).search(wxid, "hello", friend, null, 10, false)
        assertEquals(1, page.messages.size)
        assertEquals("hi", page.messages[0].content)
        assertEquals(9001L, page.messages[0].serverId)
    }

    @Test
    fun `查询语法字符按字面量处理而不炸掉搜索`() {
        val layout = seed()
        val queries = WebQueries(layout, ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey })

        // 未转义时 `"` 会让 FTS5 prepare 失败，异常被吞后表现为"搜不到"
        val quoted = queries.search(wxid, "\"hello", friend, null, 10, false)
        assertEquals(1, quoted.messages.size, "双引号应作为字面量")

        // `-`、`*` 在 FTS5 里是语法符号；转义后按字面量处理：
        // "hello-" 丢掉尾部标点仍命中；"hel*" 是字面量 hel，不构成前缀匹配
        assertEquals(1, queries.search(wxid, "hello-", friend, null, 10, false).messages.size)
        assertEquals(0, queries.search(wxid, "hel*", friend, null, 10, false).messages.size, "星号不应被当成前缀通配")
    }

    private fun md5(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
