package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.client.statement.bodyAsText
import io.ktor.server.testing.testApplication
import java.nio.file.Files
import java.nio.file.Path
import java.security.MessageDigest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

/**
 * 对接兼容测试:客户端(WeChatSync)历史契约 vs 服务器适配。
 * 覆盖 D1 先前头名 / D2 分片 / D3 行级键名别名 / D4 keys 前缀转存。
 */
class ClientCompatTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-compat")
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

    /** D1:客户端先前头名(X-Account-Id/X-Relative-Path/X-Last-Write-Time-Utc)整文件上传 */
    @Test
    fun legacyHeadersAccepted() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = "legacy-header-test".toByteArray()
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account-Id", "wxid_legacy_0001")
            header("X-Relative-Path", "msg/attach/test.txt")
            header("X-Sha256", sha256(body))
            header("X-Last-Write-Time-Utc", "2026-08-30T00:00:00Z")
            header("X-Content-Kind", "file")
            contentType(ContentType.Application.OctetStream)
            setBody(body)
        }
        assertEquals(HttpStatusCode.Created, resp.status, "先前头名应被接受")
        val target = cfg.dataDir.resolve("accounts/wxid_legacy_0001/mirror/msg/attach/test.txt")
        assertTrue(Files.exists(target), "文件应落盘")
        assertEquals(String(body), Files.readString(target))
    }

    /** D2:5MB 文件分 2 片上传 → 组装 + sha 校验一致 */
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
            val chunk = body.copyOfRange(start, end)
            val resp = client.post("/api/sync/files") {
                header("Authorization", "Bearer test-token-123")
                header("X-Account-Id", "wxid_chunk_0001")
                header("X-Relative-Path", "msg/video/big.mp4")
                header("X-Sha256", fullSha)
                header("X-Upload-Id", "test-upload-001")
                header("X-Chunk-Index", i.toString())
                header("X-Chunk-Total", total.toString())
                header("X-Content-Range", "bytes $start-${end - 1}/${body.size}")
                contentType(ContentType.Application.OctetStream)
                setBody(chunk)
            }
            val expected = if (i == total - 1) HttpStatusCode.Created else HttpStatusCode.Accepted
            assertEquals(expected, resp.status, "片 $i 响应应为 $expected")
        }

        val target = cfg.dataDir.resolve("accounts/wxid_chunk_0001/mirror/msg/video/big.mp4")
        assertTrue(Files.exists(target), "组装后文件应存在")
        val assembled = Files.readAllBytes(target)
        assertEquals(body.size, assembled.size, "组装大小应一致")
        assertEquals(fullSha, sha256(assembled), "组装后 sha256 应一致")
        // 分片区应清理
        assertTrue(!Files.exists(cfg.dataDir.resolve("uploads/test-upload-001")), "分片区应清理")
    }

    /** D2 幂等:同 uploadId 重复末片不报错(组装后目标已存在) */
    @Test
    fun chunkedUploadIdempotent() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = ByteArray(2 * 1024 * 1024) { 7 }
        val fullSha = sha256(body)
        val chunk = body.copyOfRange(0, body.size)
        for (round in 1..2) {
            val resp = client.post("/api/sync/files") {
                header("Authorization", "Bearer test-token-123")
                header("X-Account-Id", "wxid_chunk_0002")
                header("X-Relative-Path", "msg/video/again.mp4")
                header("X-Sha256", fullSha)
                header("X-Upload-Id", "test-upload-002")
                header("X-Chunk-Index", "0")
                header("X-Chunk-Total", "1")
                contentType(ContentType.Application.OctetStream)
                setBody(chunk)
            }
            assertEquals(HttpStatusCode.Created, resp.status, "第 $round 轮末片应为 201")
        }
    }

    /** D4:keys/ 前缀路径转存密钥专区 */
    @Test
    fun keysPrefixRoutedToKeysDir() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val body = "dbKey:abc\nimageXorKey:0xef\n".toByteArray()
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account-Id", "wxid_keys_0001")
            header("X-Relative-Path", "keys/wxid_keys_0001/20260830000000001.txt")
            header("X-Sha256", sha256(body))
            header("X-Content-Kind", "key")
            contentType(ContentType.Application.OctetStream)
            setBody(body)
        }
        assertEquals(HttpStatusCode.Created, resp.status)
        val target = cfg.dataDir.resolve("accounts/wxid_keys_0001/keys/20260830000000001.txt")
        assertTrue(Files.exists(target), "密钥应落密钥专区")
        assertEquals("dbKey:abc\nimageXorKey:0xef\n", Files.readString(target))
    }

    /** D3:行级载荷客户端键名(table/rowid)落库 */
    @Test
    fun rowLevelClientKeyNames() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val payload = """
            {
              "protocolVersion": 1,
              "accountId": "wxid_rows_0001",
              "databaseRelativePath": "db_storage/message/message_0.db",
              "syncMode": "incremental",
              "batchId": "b-1",
              "highWatermark": "rowid|Msg_abc=5",
              "changeKind": "changed",
              "hasMoreRows": false,
              "schema": ["CREATE TABLE IF NOT EXISTS Msg_abc (local_id INTEGER PRIMARY KEY, content TEXT)"],
              "changes": [{"table": "Msg_abc", "op": "upsert", "primaryKey": ["rowid"], "rows": [{"rowid": 1, "local_id": 1, "content": "hello"}]}],
              "rows": [{"databaseRelativePath": "db_storage/message/message_0.db", "table": "Msg_abc", "rowid": 1, "values": {"local_id": 1, "content": "hello"}}]
            }
        """.trimIndent()
        val resp = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_rows_0001")
            contentType(ContentType.Application.Json)
            setBody(payload)
        }
        assertEquals(HttpStatusCode.OK, resp.status)
        assertTrue(resp.bodyAsText().contains("\"applied\":1"), "应应用 1 行: ${resp.bodyAsText()}")

        // 重放:幂等 applied=0
        val replay = client.post("/api/sync/database-changes") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_rows_0001")
            contentType(ContentType.Application.Json)
            setBody(payload)
        }
        assertTrue(replay.bodyAsText().contains("\"applied\":0"), "重放应跳过: ${replay.bodyAsText()}")
    }
}
