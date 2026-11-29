package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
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
 * 契约 v1 测试(与客户端 WeChatSync 共同锁定):
 * - 文件镜像:单一头名 X-Account/X-Path/X-Sha256/X-Mtime,单请求(不分片)
 * - 密钥:files 端点 keys/<wxid>/<时间戳>.txt 路径转存密钥专区(单一入口)
 * - 行级:rows[].tableName/rowId,按 (表,rowid) 增量 upsert,_sync_meta 幂等
 */
class ClientCompatTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-contract")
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

    /** 契约头名整文件上传落盘 */
    @Test
    fun contractHeadersAccepted() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = "contract-v1-test".toByteArray()
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_0001")
            header("X-Path", "msg/attach/test.txt")
            header("X-Sha256", sha256(body))
            header("X-Mtime", "2026-08-30T00:00:00Z")
            header("X-Content-Kind", "file")
            contentType(ContentType.Application.OctetStream)
            setBody(body)
        }
        assertEquals(HttpStatusCode.Created, resp.status, "契约头名应被接受")
        val target = cfg.dataDir.resolve("accounts/wxid_c_0001/mirror/msg/attach/test.txt")
        assertTrue(Files.exists(target), "文件应落盘")
        assertEquals(String(body), Files.readString(target))
    }

    /** sha256 不匹配拒绝 */
    @Test
    fun shaMismatchRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_0001")
            header("X-Path", "bad.txt")
            header("X-Sha256", "0000000000000000000000000000000000000000000000000000000000000000")
            contentType(ContentType.Application.OctetStream)
            setBody("content")
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
        assertTrue(!Files.exists(cfg.dataDir.resolve("accounts/wxid_c_0001/mirror/bad.txt")), "校验失败不应落盘")
    }

    /** 分片协议:X-Upload-Id 落片 → 末片组装 + SHA 校验(契约头名) */
    @Test
    fun chunkedUploadAssembles() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = ByteArray(5 * 1024 * 1024 + 123) { (it % 251).toByte() }
        val fullSha = sha256(body)
        val chunkSize = 3 * 1024 * 1024
        val total = (body.size + chunkSize - 1) / chunkSize

        for (i in 0 until total) {
            val start = i * chunkSize
            val end = minOf(start + chunkSize, body.size)
            val resp = client.post("/api/sync/files") {
                header("Authorization", "Bearer test-token-123")
                header("X-Account", "wxid_chunk_0001")
                header("X-Path", "msg/video/big.mp4")
                header("X-Sha256", fullSha)
                header("X-Upload-Id", "contract-upload-001")
                header("X-Chunk-Index", i.toString())
                header("X-Chunk-Total", total.toString())
                contentType(ContentType.Application.OctetStream)
                setBody(body.copyOfRange(start, end))
            }
            val expected = if (i == total - 1) HttpStatusCode.Created else HttpStatusCode.Accepted
            assertEquals(expected, resp.status, "片 $i 响应应为 $expected")
        }

        val target = cfg.dataDir.resolve("accounts/wxid_chunk_0001/mirror/msg/video/big.mp4")
        assertTrue(Files.exists(target), "组装后文件应存在")
        val assembled = Files.readAllBytes(target)
        assertEquals(body.size, assembled.size, "组装大小应一致")
        assertEquals(fullSha, sha256(assembled), "组装后 sha256 应一致")
        assertTrue(!Files.exists(cfg.dataDir.resolve("uploads/contract-upload-001")), "分片区应清理")
    }

    /** 分片幂等:同 uploadId 重放末片不报错 */
    @Test
    fun chunkedUploadIdempotent() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = ByteArray(2 * 1024 * 1024) { 7 }
        val fullSha = sha256(body)
        for (round in 1..2) {
            val resp = client.post("/api/sync/files") {
                header("Authorization", "Bearer test-token-123")
                header("X-Account", "wxid_chunk_0002")
                header("X-Path", "msg/video/again.mp4")
                header("X-Sha256", fullSha)
                header("X-Upload-Id", "contract-upload-002")
                header("X-Chunk-Index", "0")
                header("X-Chunk-Total", "1")
                contentType(ContentType.Application.OctetStream)
                setBody(body)
            }
            assertEquals(HttpStatusCode.Created, resp.status, "第 $round 轮末片应为 201")
        }
    }

    /** 密钥:files 端点 keys/ 前缀转存密钥专区(单一入口) */
    @Test
    fun keysPrefixRoutedToKeysDir() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = "dbKey:abc\nimageXorKey:0xef\n".toByteArray()
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_keys")
            header("X-Path", "keys/wxid_c_keys/20260830000000001.txt")
            header("X-Sha256", sha256(body))
            header("X-Content-Kind", "key")
            contentType(ContentType.Application.OctetStream)
            setBody(body)
        }
        assertEquals(HttpStatusCode.Created, resp.status)
        val target = cfg.dataDir.resolve("accounts/wxid_c_keys/keys/20260830000000001.txt")
        assertTrue(Files.exists(target), "密钥应落密钥专区")
        assertEquals("dbKey:abc\nimageXorKey:0xef\n", Files.readString(target))
        // 不应出现在 mirror
        assertTrue(!Files.exists(cfg.dataDir.resolve("accounts/wxid_c_keys/mirror/keys")), "密钥不应进 mirror")
    }

    /** 行级:tableName/rowId 载荷落库 + 重放幂等 */
    @Test
    fun rowLevelContractKeyNames() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val key = "33".repeat(32)
        val keysDir = cfg.dataDir.resolve("accounts/wxid_c_rows/keys")
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")
        val payload = """
            {
              "protocolVersion": 1,
              "accountId": "wxid_c_rows",
              "databaseRelativePath": "db_storage/message/message_0.db",
              "syncMode": "incremental",
              "batchId": "b-1",
              "highWatermark": "rowid|Msg_abc=5",
              "changeKind": "changed",
              "hasMoreRows": false,
              "schema": ["CREATE TABLE IF NOT EXISTS Msg_abc (local_id INTEGER PRIMARY KEY, content TEXT, sort_seq INTEGER, create_time INTEGER)"],
              "changes": [{"table": "Msg_abc", "op": "upsert", "primaryKey": ["rowId"], "rows": [{"rowId": 1, "local_id": 1, "content": "hello", "sort_seq": 1000}]}],
              "rows": [{"databaseRelativePath": "db_storage/message/message_0.db", "tableName": "Msg_abc", "rowId": 1, "values": {"local_id": 1, "content": "hello", "sort_seq": 1000}}]
            }
        """.trimIndent()
        val resp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_rows")
            contentType(ContentType.Application.Json)
            setBody(payload)
        }
        assertEquals(HttpStatusCode.OK, resp.status)
        assertTrue(resp.bodyAsText().contains("\"applied\":1"), "应应用 1 行: ${resp.bodyAsText()}")

        val replay = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_rows")
            contentType(ContentType.Application.Json)
            setBody(payload)
        }
        assertTrue(replay.bodyAsText().contains("\"applied\":0"), "重放应跳过: ${replay.bodyAsText()}")

        // 落库后应自动建 sort_seq 表达式索引(消息分页加速)
        val dbFile = cfg.dataDir.resolve("accounts/wxid_c_rows/db/db_storage/message/message_0.db.sqlite")
        com.wechatsync.server.db.SqlcipherDb.open(dbFile, key).use { conn ->
            assertTrue(
                conn.query("SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'idx_%_sort'").isNotEmpty(),
                "应建立 sort_seq 表达式索引",
            )
        }
    }

    /** 网页查询:跨库消息聚合(k 路归并)+ 撤回关联 */
    @Test
    fun webQueriesAfterSync() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val key = "44".repeat(32)
        val keysDir = cfg.dataDir.resolve("accounts/wxid_c_web/keys")
        Files.createDirectories(keysDir)
        Files.writeString(keysDir.resolve("1.txt"), "dbKey: $key\n")
        // 先同步消息 + 会话
        val msgPayload = """
            {
              "accountId": "wxid_c_web",
              "databaseRelativePath": "db_storage/message/message_0.db",
              "schema": ["CREATE TABLE IF NOT EXISTS Msg_168522cab0c1c66b78bd8b6c634af06b (local_id INTEGER PRIMARY KEY, server_id INTEGER, local_type INTEGER, sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, message_content TEXT, WCDB_CT_message_content INTEGER)",
                         "CREATE TABLE IF NOT EXISTS _wcs_anti_revoke_archive_Msg_168522cab0c1c66b78bd8b6c634af06b (local_id INTEGER, server_id INTEGER, local_type INTEGER, sort_seq INTEGER, real_sender_id INTEGER, create_time INTEGER, message_content TEXT, WCDB_CT_message_content INTEGER, _wcs_source_rowid INTEGER)",
                         "CREATE TABLE IF NOT EXISTS Name2Id (user_name TEXT PRIMARY KEY, is_session INTEGER)"],
              "rows": [
                {"tableName": "Name2Id", "rowId": 1, "values": {"user_name": "wxid_c_web", "is_session": 0}},
                {"tableName": "Msg_168522cab0c1c66b78bd8b6c634af06b", "rowId": 1, "values": {"local_id": 1, "server_id": 1001, "local_type": 1, "sort_seq": 1000, "real_sender_id": 2, "create_time": 1788000000, "message_content": "原文内容", "WCDB_CT_message_content": 0}},
                {"tableName": "Msg_168522cab0c1c66b78bd8b6c634af06b", "rowId": 2, "values": {"local_id": 2, "server_id": 1002, "local_type": 10000, "sort_seq": 1001, "real_sender_id": 2, "create_time": 1788000001, "message_content": "<sysmsg type=\"revokemsg\"><newmsgid>1001</newmsgid></sysmsg>", "WCDB_CT_message_content": 0}},
                {"tableName": "_wcs_anti_revoke_archive_Msg_168522cab0c1c66b78bd8b6c634af06b", "rowId": 1, "values": {"local_id": 1, "server_id": 1001, "local_type": 1, "sort_seq": 1000, "real_sender_id": 2, "create_time": 1788000000, "message_content": "原文内容", "WCDB_CT_message_content": 0, "_wcs_source_rowid": 1}}
              ],
              "hasMoreRows": false
            }
        """.trimIndent()
        val syncResp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_c_web")
            contentType(ContentType.Application.Json)
            setBody(msgPayload)
        }
        val syncBody = syncResp.bodyAsText()
        assertTrue(syncResp.status == HttpStatusCode.OK, "同步应成功: $syncBody")

        // 诊断:直接检查落库
        val dbFile = cfg.dataDir.resolve("accounts/wxid_c_web/db/db_storage/message/message_0.db.sqlite")
        var diag = "dbExists=" + Files.exists(dbFile)
        if (Files.exists(dbFile)) {
            com.wechatsync.server.db.SqlcipherDb.open(dbFile, key).use { conn ->
                diag += " tables=" + conn.queryOne(
                    "SELECT group_concat(name) AS n FROM sqlite_master WHERE type='table'"
                )?.get("n")
                diag += " count=" + (conn.queryOne(
                    "SELECT COUNT(*) AS c FROM \"Msg_168522cab0c1c66b78bd8b6c634af06b\""
                )?.get("c") as? Number)?.toInt()
            }
        }

        // 网页端登录
        val setupToken = ServerConfig.load(mapOf("WECHATSYNC_DATA_DIR" to cfg.dataDir.toString())).setupToken!!
        client.post("/api/web/setup") {
            contentType(ContentType.Application.Json)
            setBody("""{"setupToken":"$setupToken","password":"test12345"}""")
        }
        val login = client.post("/api/web/login") {
            contentType(ContentType.Application.Json)
            setBody("""{"password":"test12345"}""")
        }
        val token = kotlinx.serialization.json.Json.parseToJsonElement(login.bodyAsText()).jsonObject["token"]!!.jsonPrimitive.content

        // 会话消息查询(需先同步 session.db 才会出现在会话列表;直接查消息)
        val msgResp = client.get("/api/web/wxid_c_web/messages?session=wxid_friend_abc&limit=10") {
            header("Authorization", "Bearer $token")
        }
        assertEquals(HttpStatusCode.OK, msgResp.status, diag)
        val body = msgResp.bodyAsText()
        assertTrue(body.contains("\"isRevoke\":true"), "撤回行应标记: $body")
        assertTrue(body.contains("\"revokeOriginal\":null"), "默认原样模式不返回原文: $body")

        val origResp = client.get("/api/web/wxid_c_web/messages?session=wxid_friend_abc&limit=10&revoke=original") {
            header("Authorization", "Bearer $token")
        }
        assertEquals(HttpStatusCode.OK, origResp.status, diag)
        val origBody = origResp.bodyAsText()
        assertTrue(origBody.contains("\"revokeOriginal\":\"原文内容\""), "original 模式应关联归档原文: $origBody")
    }
}
