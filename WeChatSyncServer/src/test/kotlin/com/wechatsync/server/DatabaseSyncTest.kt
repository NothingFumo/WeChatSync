package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.request.HttpRequestBuilder
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.nio.file.Files
import java.sql.DriverManager
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class DatabaseSyncTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-db-test")
        return ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to tmp.toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
    }

    private val requestBody = """
        {
          "databaseRelativePath": "db_storage/message/message_0.db",
          "changeKind": "changed",
          "schema": [
            "CREATE TABLE IF NOT EXISTS Msg_abc (local_id INTEGER PRIMARY KEY, content TEXT, create_time INTEGER)",
            "CREATE TABLE IF NOT EXISTS Name2Id (user_name TEXT PRIMARY KEY, is_session INTEGER)"
          ],
          "rows": [
            {"tableName": "Msg_abc", "rowId": 1, "values": {"local_id": 1, "content": "hello", "create_time": 1725000000}},
            {"tableName": "Msg_abc", "rowId": 2, "values": {"local_id": 2, "content": "world", "create_time": 1725000001}},
            {"tableName": "Name2Id", "rowId": 9, "values": {"user_name": "wxid_friend", "is_session": 0}}
          ],
          "watermarks": [
            {"tableName": "Msg_abc", "rowId": 2},
            {"tableName": "Name2Id", "rowId": 9}
          ],
          "hasMoreRows": false,
          "rowReadStatus": "ok"
        }
    """.trimIndent()

    @Test
    fun applyBatchThenIdempotentReplay() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val headers: io.ktor.client.request.HttpRequestBuilder.() -> Unit = {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_test")
            contentType(ContentType.Application.Json)
        }

        // 首次提交
        val first = client.post("/api/sync/database-changes") {
            headers()
            setBody(requestBody)
        }
        assertEquals(HttpStatusCode.OK, first.status)

        // 重放:幂等,applied 应为 0
        val replay = client.post("/api/sync/database-changes") {
            headers()
            setBody(requestBody)
        }
        assertEquals(HttpStatusCode.OK, replay.status)
        val replayBody = replay.bodyAsText()
        assertTrue(replayBody.contains("\"applied\":0"), "重放应全部跳过: $replayBody")

        // 验证落库内容
        val dbFile = cfg.dataDir.resolve("accounts/wxid_test/db/db_storage/message/message_0.db.sqlite")
        assertTrue(Files.exists(dbFile), "重建库文件应存在")
        DriverManager.getConnection("jdbc:sqlite:${dbFile.toAbsolutePath()}").use { conn ->
            conn.createStatement().use { st ->
                val rs = st.executeQuery("SELECT COUNT(*) FROM Msg_abc")
                rs.next()
                assertEquals(2, rs.getInt(1), "Msg_abc 应有 2 行")
            }
            conn.createStatement().use { st ->
                val rs = st.executeQuery("SELECT content FROM Msg_abc WHERE local_id = 1")
                rs.next()
                assertEquals("hello", rs.getString(1))
            }
            conn.createStatement().use { st ->
                val rs = st.executeQuery("SELECT COUNT(*) FROM _sync_meta")
                rs.next()
                assertEquals(3, rs.getInt(1), "水位应记录 3 个键")
            }
        }
    }

    @Test
    fun invalidDatabasePathRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_test")
            contentType(ContentType.Application.Json)
            setBody("""{"databaseRelativePath":"../../evil.db","rows":[]}""")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
    }

    @Test
    fun missingAccountRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            contentType(ContentType.Application.Json)
            setBody("""{"databaseRelativePath":"db_storage/session/session.db","rows":[]}""")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
    }
}
