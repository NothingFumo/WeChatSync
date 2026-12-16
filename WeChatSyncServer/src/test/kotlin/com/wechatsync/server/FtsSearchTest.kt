package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.web.KeyReader
import com.wechatsync.server.web.MessageQuery
import com.wechatsync.server.web.MessageReader
import com.wechatsync.server.web.kindName
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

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
        ReplicaDatabase.open(ftsPath, key, isFts = true).applyBatch(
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
        val page = MessageReader(ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey })
            .page(wxid, MessageQuery(session = friend, q = "hello", limit = 10))
        assertEquals(1, page.messages.size)
        assertEquals("hi", page.messages[0].content)
        assertEquals(9001L, page.messages[0].serverId)
    }

    @Test
    fun `类型过滤在 SQL 里完成，不会因为先分页而丢结果`() {
        val layout = seedMany()
        val queries = MessageReader(ReplicaStore(layout) { w -> KeyReader(layout).latest(w)?.dbKey })

        // 10 条命中里 5 条图片、5 条文本；limit=5 时若先分页再过滤，可能一条都取不到
        val page = queries.page(wxid, MessageQuery(session = friend, q = "hello", limit = 5, kind = "image"))
        assertEquals(5, page.messages.size)
        assertTrue(page.messages.all { it.kindName() == "image" }, "只应返回图片消息")
    }

    @Test
    fun `时间范围按 create_time 过滤而不是 sort_seq`() {
        val layout = seedMany()
        val queries = MessageReader(ReplicaStore(layout) { w -> KeyReader(layout).latest(w)?.dbKey })

        // seedMany 的 create_time = 1788000000 + i，sort_seq = 1000 + i（两者刻意不同步）
        val page = queries.page(wxid, MessageQuery(session = friend, q = "hello", limit = 10, from = 1788000003L, to = 1788000005L))
        assertEquals(3, page.messages.size)
        assertTrue(page.messages.all { it.createTime in 1788000003L..1788000005L })
    }

    @Test
    fun `指定发送者时按 sender_id 在 SQL 里过滤`() {
        val layout = seedMany()
        val queries = MessageReader(ReplicaStore(layout) { w -> KeyReader(layout).latest(w)?.dbKey })

        // seedMany 的 name2id 把 friend 映射为 rowid 1，索引里 sender_id 恒为 1
        assertEquals(10, queries.page(wxid, MessageQuery(session = friend, q = "hello", limit = 10, sender = friend)).messages.size)
        // 不存在的发送者直接返回空，而不是先取页再筛
        assertEquals(0, queries.page(wxid, MessageQuery(session = friend, q = "hello", limit = 10, sender = "wxid_nobody")).messages.size)
    }

    /** 10 条命中：偶数行是图片（local_type=3），奇数行是文本（local_type=1）。 */
    private fun seedMany(): StorageLayout {
        val layout = StorageLayout(Files.createTempDirectory("wcs-fts-many"))
        Files.createDirectories(layout.keysDir(wxid))
        Files.writeString(layout.keysDir(wxid).resolve("1.txt"), "dbKey: $key\n")

        val ftsRows = ArrayList<SyncedRow>()
        val msgRows = ArrayList<SyncedRow>()
        for (i in 1..10) {
            val localType = if (i % 2 == 0) 3L else 1L
            ftsRows += SyncedRow(
                "message_fts_v4_0_content", i.toLong(),
                mapOf(
                    "c0" to "hello $i",
                    "c1" to i.toLong(),
                    "c2" to (1000L + i),
                    "c3" to localType,
                    "c4" to 1L,
                    "c5" to 1L,
                    "c6" to (1788000000L + i),
                ),
            )
            ftsRows += SyncedRow(
                "message_fts_v4_aux_0", i.toLong(),
                mapOf("session_id" to 1L, "sort_seq" to (1000L + i), "message_local_id" to i.toLong()),
            )
            msgRows += SyncedRow(
                "Msg_${md5(friend)}", i.toLong(),
                mapOf(
                    "local_id" to i.toLong(), "server_id" to (9000L + i), "local_type" to localType,
                    "sort_seq" to (1000L + i), "real_sender_id" to 1L, "create_time" to (1788000000L + i),
                    "message_content" to "hi $i", "WCDB_CT_message_content" to 0L,
                ),
            )
        }
        ftsRows += SyncedRow("name2id", 1, mapOf("id" to 1L, "username" to friend))

        ReplicaDatabase.open(layout.resolveDbTarget(wxid, "db_storage/message/message_fts.db")!!, key, isFts = true).applyBatch(
            listOf(
                "CREATE VIRTUAL TABLE message_fts_v4_0 USING fts5(tokenize = 'MMFtsTokenizer disable_pinyin', " +
                    "acontent, message_local_id UNINDEXED, sort_seq UNINDEXED, local_type UNINDEXED, " +
                    "session_id UNINDEXED, sender_id UNINDEXED, create_time UNINDEXED)",
                "CREATE TABLE message_fts_v4_aux_0(message_local_id INTEGER, sort_seq INTEGER, session_id INTEGER, " +
                    "CONSTRAINT pk PRIMARY KEY(session_id, message_local_id, sort_seq))",
                "CREATE TABLE name2id(id INTEGER PRIMARY KEY, username TEXT)",
            ),
            ftsRows,
        )

        val table = "Msg_${md5(friend)}"
        ReplicaDatabase.open(layout.resolveDbTarget(wxid, "db_storage/message/message_0.db")!!, key).applyBatch(
            listOf(
                "CREATE TABLE \"$table\" (local_id INTEGER PRIMARY KEY, server_id INTEGER, local_type INTEGER, " +
                    "sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, message_content TEXT, " +
                    "WCDB_CT_message_content INTEGER)",
                "CREATE TABLE Name2Id (user_name TEXT PRIMARY KEY)",
            ),
            listOf(SyncedRow("Name2Id", 1, mapOf("user_name" to friend))) + msgRows,
        )
        return layout
    }

    @Test
    fun `查询语法字符按字面量处理而不炸掉搜索`() {
        val layout = seed()
        val queries = MessageReader(ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey })

        // 未转义时 `"` 会让 FTS5 prepare 失败，异常被吞后表现为"搜不到"
        val quoted = queries.page(wxid, MessageQuery(session = friend, q = "\"hello", limit = 10))
        assertEquals(1, quoted.messages.size, "双引号应作为字面量")

        // `-`、`*` 在 FTS5 里是语法符号；转义后按字面量处理：
        // "hello-" 丢掉尾部标点仍命中；"hel*" 是字面量 hel，不构成前缀匹配
        assertEquals(1, queries.page(wxid, MessageQuery(session = friend, q = "hello-", limit = 10)).messages.size)
        assertEquals(0, queries.page(wxid, MessageQuery(session = friend, q = "hel*", limit = 10)).messages.size, "星号不应被当成前缀通配")
    }

    private fun md5(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
