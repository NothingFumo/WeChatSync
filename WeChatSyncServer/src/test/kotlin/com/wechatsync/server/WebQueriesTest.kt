package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.web.WebQueries
import kotlin.test.Test
import kotlin.test.assertTrue
import java.nio.file.Files
import java.nio.file.Path
import java.sql.DriverManager
import java.util.Locale

/** 手动构造与冒烟相同的数据,直接驱动 WebQueries 定位查询问题 */
class WebQueriesTest {

    private fun seed(): Pair<ServerConfig, StorageLayout> {
        val tmp = Files.createTempDirectory("wcss-wq")
        val cfg = ServerConfig.load(mapOf("WECHATSYNC_DATA_DIR" to tmp.toString()))
        val layout = StorageLayout(cfg.dataDir)
        val wxid = "wxid_test_0001"

        // message_0.db:会话表 + Name2Id
        val msgDb = layout.resolveDbTarget(wxid, "db_storage/message/message_0.db")!!
        msgDb.parent?.toFile()?.mkdirs()
        val friend = "wxid_friend_abc"
        val table = "Msg_" + md5(friend)
        DriverManager.getConnection("jdbc:sqlite:${msgDb.toAbsolutePath()}").use { conn ->
            conn.createStatement().use { st ->
                st.execute("CREATE TABLE IF NOT EXISTS $table (local_id INTEGER PRIMARY KEY, server_id INTEGER, local_type INTEGER, sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, message_content TEXT)")
                st.execute("CREATE TABLE IF NOT EXISTS Name2Id (user_name TEXT PRIMARY KEY, is_session INTEGER)")
                st.execute("INSERT INTO $table (local_id, server_id, local_type, sort_seq, real_sender_id, create_time, message_content) VALUES (1, 1001, 1, 1000, 2, 1788000000, 'hello')")
                st.execute("INSERT INTO Name2Id (user_name, is_session) VALUES ('wxid_test_0001', 0)")
            }
        }

        // contact.db
        val contactDb = layout.resolveDbTarget(wxid, "db_storage/contact/contact.db")!!
        contactDb.parent?.toFile()?.mkdirs()
        DriverManager.getConnection("jdbc:sqlite:${contactDb.toAbsolutePath()}").use { conn ->
            conn.createStatement().use { st ->
                st.execute("CREATE TABLE IF NOT EXISTS contact (id INTEGER PRIMARY KEY, username TEXT, local_type INTEGER, remark TEXT, nick_name TEXT, head_img_md5 TEXT, delete_flag INTEGER)")
                st.execute("INSERT INTO contact (id, username, local_type, remark, nick_name, delete_flag) VALUES (1, 'wxid_friend_abc', 1, '', '测试好友', 0)")
            }
        }
        return cfg to layout
    }

    @Test
    fun queriesReturnSeededData() {
        val (cfg, layout) = seed()
        val q = WebQueries(layout)
        val wxid = "wxid_test_0001"

        // 诊断:路径/文件/JDBC 直连
        val dbPath = layout.resolveDbTarget(wxid, "db_storage/contact/contact.db")
        var diag = "dbPath=" + dbPath + " exists=" + (dbPath != null && Files.isRegularFile(dbPath))
        if (dbPath != null) {
            try {
                DriverManager.getConnection("jdbc:sqlite:${dbPath.toAbsolutePath()}").use { conn ->
                    conn.createStatement().use { st ->
                        st.executeQuery("SELECT COUNT(*) FROM contact").use { rs ->
                            rs.next()
                            diag += " count=" + rs.getInt(1)
                        }
                    }
                }
            } catch (e: Throwable) {
                diag += " jdbcErr=" + e
            }
        }
        // sqlite-jdbc rowid 行为实验:二分定位
        val msgDb = layout.resolveDbTarget(wxid, "db_storage/message/message_0.db")!!
        try {
            DriverManager.getConnection("jdbc:sqlite:${msgDb.toAbsolutePath()}").use { conn ->
                conn.createStatement().use { st ->
                    runCatching { st.executeQuery("SELECT rowid FROM \"Msg_168522cab0c1c66b78bd8b6c634af06b\" LIMIT 1").use { diag += " A" + it.next() } }
                        .onFailure { diag += " AErr=" + it.message }
                    runCatching { st.executeQuery("SELECT rowid, local_id, server_id, local_type, create_time, sort_seq, real_sender_id, message_content FROM \"Msg_168522cab0c1c66b78bd8b6c634af06b\" LIMIT 1").use { diag += " B" + it.next() } }
                        .onFailure { diag += " BErr=" + it.message }
                    runCatching { st.executeQuery("SELECT rowid FROM \"Msg_168522cab0c1c66b78bd8b6c634af06b\" WHERE 1=1 ORDER BY COALESCE(sort_seq, create_time * 1000) DESC LIMIT 10").use { diag += " C" + it.next() } }
                        .onFailure { diag += " CErr=" + it.message }
                    runCatching { st.executeQuery("SELECT rowid, local_id, server_id, local_type, create_time, sort_seq, real_sender_id, message_content FROM \"Msg_168522cab0c1c66b78bd8b6c634af06b\" WHERE 1=1 ORDER BY COALESCE(sort_seq, create_time * 1000) DESC LIMIT 10").use { diag += " D" + it.next() } }
                        .onFailure { diag += " DErr=" + it.message }
                }
            }
        } catch (e: Throwable) {
            diag += " outerErr=" + e.message
        }
        diag += " "
        val contacts = q.contacts(wxid)
        diag += " contacts=" + contacts
        assertTrue(contacts.isNotEmpty(), diag)

        val page = q.messages(wxid, "wxid_friend_abc", null, 10)
        assertTrue(page.messages.isNotEmpty(), diag + " messages=" + page.messages)
    }

    private fun md5(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
