package com.wechatsync.server

import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.header
import io.ktor.client.statement.bodyAsText
import io.ktor.client.request.post
import io.ktor.client.request.get
import io.ktor.client.request.setBody
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.nio.file.Files
import java.security.MessageDigest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

/**
 * 回归回归测试:复审计 A1-A6 + 低项修复的断言锁定。
 */
class SecurityTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-sec")
        return ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to tmp.toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
    }

    private fun sha256(bytes: ByteArray): String {
        val d = MessageDigest.getInstance("SHA-256").digest(bytes)
        return d.joinToString("") { "%02x".format(it) }
    }

    /** A4:web 路由 wxid 穿越被拒(需先同步一个合法账号确认正常路径可用) */
    @Test
    fun webWxidTraversalRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        // 未登录时 wxid 校验应先于认证:非法 wxid(含穿越形态)应 400(而非 401)
        for (evil in listOf("/api/web/..evil/sessions", "/api/web/%2e%2e%2fevil/sessions")) {
            val resp = client.get(evil) {
            }
            val body = resp.bodyAsText()
            assertEquals(HttpStatusCode.BadRequest, resp.status, "非法 wxid 应 400: $evil body=$body")
        }
    }

    /** S2/A2:非法 uploadId 拒绝 */
    @Test
    fun invalidUploadIdRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_ok")
            header("X-Path", "a.txt")
            header("X-Upload-Id", "../../..")
            header("X-Chunk-Index", "0")
            header("X-Chunk-Total", "1")
            contentType(ContentType.Application.OctetStream)
            setBody("x")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
    }

    /** S1:非法账号拒绝 */
    @Test
    fun invalidAccountRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "../evil")
            header("X-Path", "a.txt")
            contentType(ContentType.Application.OctetStream)
            setBody("x")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
    }

    /** S4:非法 md5 拒绝(路由前置) */
    @Test
    fun invalidMd5Rejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        // setup + login 拿会话
        val st = ServerConfig.load(mapOf("WECHATSYNC_DATA_DIR" to cfg.dataDir.toString())).setupToken!!
        client.post("/api/web/setup") {
            contentType(ContentType.Application.Json)
            setBody("""{"setupToken":"$st","password":"test12345"}""")
        }
        val login = client.post("/api/web/login") {
            contentType(ContentType.Application.Json)
            setBody("""{"password":"test12345"}""")
        }
        val token = kotlinx.serialization.json.Json.parseToJsonElement(login.bodyAsText())
            .jsonObject["token"]!!.jsonPrimitive.content
        val resp = client.get("/api/web/wxid_ok/image?session=wxid_f&md5=../../x") {
            header("Authorization", "Bearer $token")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status, "非法 md5 应 400")
    }

    /** S6:登录限速 5 次失败后 429 */
    @Test
    fun loginRateLimited() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        var last = HttpStatusCode.OK
        for (i in 1..6) {
            val resp = client.post("/api/web/login") {
                contentType(ContentType.Application.Json)
                setBody("""{"password":"wrong"}""")
            }
            last = resp.status
        }
        assertEquals(HttpStatusCode.TooManyRequests, last, "第 6 次应 429")
    }

    /** A1:同步后重建库 journal_mode 应为 wal */
    @Test
    fun walModeEnabled() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val key = "66".repeat(32)
        val keysDir = cfg.dataDir.resolve("accounts/wxid_wal/keys")
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")
        val payload = """
            {
              "databaseRelativePath": "db_storage/message/message_0.db",
              "schema": ["CREATE TABLE IF NOT EXISTS Msg_t (local_id INTEGER PRIMARY KEY, content TEXT, sort_seq INTEGER, create_time INTEGER)"],
              "rows": [{"tableName": "Msg_t", "rowId": 1, "values": {"local_id": 1, "content": "hi", "sort_seq": 1, "create_time": 1}}],
              "hasMoreRows": false
            }
        """.trimIndent()
        val resp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_wal")
            contentType(ContentType.Application.Json)
            setBody(payload)
        }
        assertEquals(HttpStatusCode.OK, resp.status)
        val dbFile = cfg.dataDir.resolve("accounts/wxid_wal/db/db_storage/message/message_0.db.sqlite")
        com.wechatsync.server.db.SqlcipherDb.open(dbFile, key).use { conn ->
            val mode = conn.queryOne("PRAGMA journal_mode")?.get("journal_mode") as? String
            assertEquals("wal", mode?.lowercase(), "journal_mode 应为 wal")
        }
    }

    /** 低项:PBKDF2 历史哈希(4096 轮)登录成功自动升级回写 600k */
    @Test
    fun pbkdf2LegacyHashUpgraded() {
        val tmp = Files.createTempDirectory("wcss-pbkdf2")
        val cfg = ServerConfig.load(mapOf("WECHATSYNC_DATA_DIR" to tmp.toString()))
        // 手工构造历史参数哈希(4096 轮)
        val salt = ByteArray(16) { it.toByte() }
        val spec = javax.crypto.spec.PBEKeySpec("test12345".toCharArray(), salt, 4096, 256)
        val hash = javax.crypto.SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256")
            .generateSecret(spec).encoded
        cfg.saveProp("adminSalt", salt.joinToString("") { "%02x".format(it) })
        cfg.saveProp("adminPasswordHash", hash.joinToString("") { "%02x".format(it) })
        cfg.saveProp("setupToken", null)

        val auth = AdminAuth(cfg)
        assertTrue(auth.verifyPassword("test12345"), "历史哈希应能验证")
        assertEquals("600000", cfg.props().getProperty("adminPbkdf2Iterations"), "验证后应回写 600k 迭代")
    }
}
