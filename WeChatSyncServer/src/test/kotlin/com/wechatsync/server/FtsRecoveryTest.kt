package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.db.ReplicaDatabase
import com.wechatsync.server.db.SqlcipherDb
import com.wechatsync.server.db.SyncedRow
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

class FtsRecoveryTest {

    private val key = "66".repeat(32)
    private val ftsDdl = listOf(
        "CREATE VIRTUAL TABLE message_fts_v4_0 USING fts5(tokenize = 'MMFtsTokenizer disable_pinyin', " +
            "acontent, message_local_id UNINDEXED, sort_seq UNINDEXED, local_type UNINDEXED, " +
            "session_id UNINDEXED, sender_id UNINDEXED, create_time UNINDEXED)",
    )

    @Test
    fun `FTS 失败返回错误并进入 dirty 重试，下次批次恢复`() = testApplication {
        val cfg = ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to Files.createTempDirectory("wcss-fts-recovery").toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
        application { module(cfg) }
        val keysDir = cfg.dataDir.resolve("accounts/wxid_fts_rec/keys")
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")

        val headers: io.ktor.client.request.HttpRequestBuilder.() -> Unit = {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_fts_rec")
            contentType(ContentType.Application.Json)
        }
        val failedBody = """
            {
              "databaseRelativePath": "db_storage/message/message_fts.db",
              "schema": [],
              "rows": [
                {"tableName": "message_fts_v4_0_content", "rowId": 1, "values": {"c0": "hello"}}
              ],
              "watermarks": []
            }
        """.trimIndent()
        val failed = client.post("/api/sync/database-changes") {
            headers()
            setBody(failedBody)
        }
        assertEquals(HttpStatusCode.OK, failed.status)
        val failedText = failed.bodyAsText()
        val failedJson = Json.parseToJsonElement(failedText).jsonObject
        assertEquals(1, failedJson.getValue("indexErrors").jsonArray.size, failedText)
        assertEquals(
            "message_fts_v4_0_content",
            failedJson.getValue("indexErrors").jsonArray[0].jsonObject.getValue("table").jsonPrimitive.content,
        )

        val dbPath = cfg.dataDir.resolve("accounts/wxid_fts_rec/db/db_storage/message/message_fts.db.sqlite")
        SqlcipherDb.open(dbPath, key, registerTokenizer = true).use { db ->
            val dirty = db.queryOne("SELECT value FROM _sync_meta WHERE key = 'fts:dirty'")?.get("value")
            assertEquals("1", dirty)
            assertEquals(1, (db.queryOne("SELECT COUNT(*) AS c FROM _wcs_fts_retry")?.get("c") as? Number)?.toInt())
        }

        val recoveryBody = buildString {
            append("""{"databaseRelativePath":"db_storage/message/message_fts.db","schema":[""")
            append(kotlinx.serialization.json.JsonPrimitive(ftsDdl.single()).toString())
            append("""],"rows":[],"watermarks":[]}""")
        }
        val recovered = client.post("/api/sync/database-changes") {
            headers()
            setBody(recoveryBody)
        }
        assertEquals(HttpStatusCode.OK, recovered.status)
        val recoveredText = recovered.bodyAsText()
        val recoveredJson = Json.parseToJsonElement(recoveredText).jsonObject
        assertTrue(recoveredJson.getValue("indexErrors").jsonArray.isEmpty(), recoveredText)

        SqlcipherDb.open(dbPath, key, registerTokenizer = true).use { db ->
            assertTrue(db.queryOne("SELECT value FROM _sync_meta WHERE key = 'fts:dirty'") == null)
            assertEquals(0, (db.queryOne("SELECT COUNT(*) AS c FROM _wcs_fts_retry")?.get("c") as? Number)?.toInt())
            val hits = db.query("SELECT rowid AS rid FROM message_fts_v4_0 WHERE message_fts_v4_0 MATCH ?", listOf("hello"))
            assertEquals(1, hits.size)
        }
    }

    @Test
    fun `启动恢复会重放 dirty 重试队列`() {
        val dir = Files.createTempDirectory("wcss-fts-startup")
        val path = dir.resolve("message_fts.db.sqlite")
        val failed = ReplicaDatabase.open(path, key, isFts = true).applyBatchReport(
            emptyList(),
            listOf(SyncedRow("message_fts_v4_0_content", 1, mapOf("c0" to "hello"))),
        )
        assertEquals(1, failed.indexErrors.size)
        SqlcipherDb.open(path, key, registerTokenizer = true).use { db ->
            db.exec(ftsDdl.single())
        }
        val recovered = ReplicaDatabase.open(path, key, isFts = true).recoverDirtyFts()
        assertTrue(recovered.isEmpty())
        SqlcipherDb.open(path, key, registerTokenizer = true).use { db ->
            val hits = db.query("SELECT rowid AS rid FROM message_fts_v4_0 WHERE message_fts_v4_0 MATCH ?", listOf("hello"))
            assertEquals(1, hits.size)
        }
    }
}
