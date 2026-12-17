package com.wechatsync.server

import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.web.KeyReader
import com.wechatsync.server.web.MessageQuery
import com.wechatsync.server.web.MessageReader
import com.wechatsync.server.web.WebQueries
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue


/** 用加密重建库播种,直接驱动 WebQueries 的查询/解压路径 */
class WebQueriesTest {

    private val wxid = "wxid_test_0001"
    private val key = "22".repeat(32)
    private val friend = "wxid_friend_abc"

    private fun seed(): StorageLayout {
        val tmp = Files.createTempDirectory("wcss-wq")
        val layout = StorageLayout(tmp)

        val keysDir = layout.keysDir(wxid)
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")

        val table = "Msg_" + md5(friend)
        val msgDb = layout.resolveDbTarget(wxid, "db_storage/message/message_0.db")!!
        ReplicaDatabase.open(msgDb, key).applyBatch(
            listOf(
                "CREATE TABLE \"$table\" (local_id INTEGER PRIMARY KEY, server_id INTEGER, " +
                    "local_type INTEGER, sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, " +
                    "message_content TEXT, WCDB_CT_message_content INTEGER)",
                "CREATE TABLE Name2Id (user_name TEXT PRIMARY KEY)",
            ),
            listOf(
                SyncedRow("Name2Id", 1, mapOf("user_name" to wxid)),
                SyncedRow("Name2Id", 2, mapOf("user_name" to friend)),
                SyncedRow(
                    table, 1, mapOf(
                        "local_id" to 1L, "server_id" to 1001L, "local_type" to 1L,
                        "sort_seq" to 1000L, "real_sender_id" to 2L, "create_time" to 1788000000L,
                        "message_content" to "hello", "WCDB_CT_message_content" to 0L,
                    )
                ),
            ),
        )

        val contactDb = layout.resolveDbTarget(wxid, "db_storage/contact/contact.db")!!
        ReplicaDatabase.open(contactDb, key).applyBatch(
            listOf(
                "CREATE TABLE contact (id INTEGER PRIMARY KEY, username TEXT, local_type INTEGER, " +
                    "remark TEXT, nick_name TEXT, alias TEXT, description TEXT, head_img_md5 TEXT, delete_flag INTEGER)"
            ),
            listOf(
                SyncedRow(
                    "contact", 1, mapOf(
                        "id" to 1L, "username" to friend, "local_type" to 1L,
                        "remark" to "", "nick_name" to "测试好友", "delete_flag" to 0L,
                    )
                )
            ),
        )
        return layout
    }

    @Test
    fun queriesReturnSeededData() {
        val layout = seed()
        val store = ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }
        val q = WebQueries(layout, store)

        val contacts = q.contacts(wxid)
        assertEquals("测试好友", contacts.firstOrNull()?.displayName)

        val page = MessageReader(store).page(wxid, MessageQuery(session = friend, limit = 10))
        assertEquals(1, page.messages.size)
        assertEquals("hello", page.messages[0].content)
        assertTrue(page.messages[0].serverId == 1001L)
    }

    @Test
    fun moments_filterDateRangeInSql() {
        val layout = seed()
        val store = ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }
        val q = WebQueries(layout, store)
        val base = 1788000000L
        seedMoments(
            layout,
            listOf(
                momentRow(1, base, textXml("最早")),
                momentRow(2, base + 100, textXml("中间")),
                momentRow(3, base + 200, textXml("最晚")),
            ),
        )

        val hits = q.moments(wxid, before = null, limit = 10, from = base + 100, to = base + 100)
        assertEquals(1, hits.size)
        assertEquals("中间", hits[0].text)
        assertEquals(base + 100, hits[0].createTime)
    }

    @Test
    fun moments_kindFilterPagesPastNonMatchingRows() {
        val layout = seed()
        val store = ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }
        val q = WebQueries(layout, store)
        val base = 1788000000L
        val rows = ArrayList<SyncedRow>()
        // 25 条更新的纯文本动态排在前；limit*5=5 的启发式只会看到前 5 条文本而漏掉图片
        for (i in 0 until 25) {
            rows += momentRow(i + 1, base + 100 + i, textXml("文本$i"))
        }
        rows += momentRow(26, base, imageXml("图片"))
        seedMoments(layout, rows)

        val hits = q.moments(wxid, before = null, limit = 1, kind = "image")
        assertEquals(1, hits.size)
        assertEquals("图片", hits[0].text)
        assertEquals("image", hits[0].media.single().kind)
    }

    @Test
    fun queryFailure_propagatesInsteadOfEmptyList() {
        val layout = seed()
        val badWxid = "wxid_broken"
        Files.createDirectories(layout.keysDir(badWxid))
        Files.writeString(layout.keysDir(badWxid).resolve("1.txt"), "dbKey: $key\n")
        val contactDb = layout.resolveDbTarget(badWxid, "db_storage/contact/contact.db")!!
        ReplicaDatabase.open(contactDb, key).applyBatch(
            listOf("CREATE TABLE other (x INTEGER)"),
            emptyList(),
        )
        val store = ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }
        val q = WebQueries(layout, store)
        assertFailsWith<Exception> { q.contacts(badWxid) }
    }

    private fun seedMoments(layout: StorageLayout, rows: List<SyncedRow>) {
        val snsDb = layout.resolveDbTarget(wxid, "db_storage/sns/sns.db")!!
        ReplicaDatabase.open(snsDb, key).applyBatch(
            listOf("CREATE TABLE \"SnsTimeLine\" (tid INTEGER, user_name TEXT, content TEXT)"),
            rows,
        )
    }

    private fun momentRow(rowId: Int, seconds: Long, content: String): SyncedRow =
        SyncedRow(
            "SnsTimeLine",
            rowId.toLong(),
            mapOf(
                "tid" to tidAt(seconds),
                "user_name" to friend,
                "content" to content,
            ),
        )

    private fun tidAt(seconds: Long): Long = (seconds * 1000L) shl 23

    private fun textXml(text: String): String =
        "<SnsDataItem><TimelineObject><desc>$text</desc></TimelineObject></SnsDataItem>"

    private fun imageXml(text: String): String =
        "<SnsDataItem><TimelineObject><desc>$text</desc><media><url token=\"tok\">https://example.com/a.jpg</url></media></TimelineObject></SnsDataItem>"

    private fun md5(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
