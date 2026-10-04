package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import java.io.ByteArrayOutputStream
import java.nio.file.Files
import java.security.MessageDigest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

/**
 * 批包(tar)端点测试:大量小文件打包上传、路径穿越拒绝、母包校验、上限。
 */
class BatchSyncTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-batch")
        return ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to tmp.toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
    }

    /** 构造 ustar tar(仅普通文件) */
    private fun buildTar(entries: List<Pair<String, ByteArray>>): ByteArray {
        val out = ByteArrayOutputStream()
        for ((name, content) in entries) {
            val header = ByteArray(512)
            val nameBytes = name.toByteArray(Charsets.UTF_8)
            require(nameBytes.size <= 100) { "name too long" }
            System.arraycopy(nameBytes, 0, header, 0, nameBytes.size)
            writeOctal(header, 100, 8, 0b110100100) // mode 0644
            writeOctal(header, 108, 8, 0)            // uid
            writeOctal(header, 116, 8, 0)            // gid
            writeOctal(header, 124, 12, content.size.toLong())
            writeOctal(header, 136, 12, 0)           // mtime
            header[156] = '0'.code.toByte()          // typeflag 普通文件
            System.arraycopy("ustar".toByteArray(), 0, header, 257, 5)
            // checksum:先置空格再求和
            for (i in 148 until 156) header[i] = ' '.code.toByte()
            var sum = 0
            for (b in header) sum += (b.toInt() and 0xFF)
            writeOctal(header, 148, 6, sum.toLong())
            header[154] = 0
            header[155] = ' '.code.toByte()
            out.write(header)
            out.write(content)
            val pad = (512 - content.size % 512) % 512
            if (pad > 0) out.write(ByteArray(pad))
        }
        out.write(ByteArray(1024)) // 结束块
        return out.toByteArray()
    }

    private fun writeOctal(buf: ByteArray, offset: Int, len: Int, value: Long) {
        val s = java.lang.Long.toOctalString(value).padStart(len - 1, '0') + "\u0000"
        val bytes = s.toByteArray(Charsets.ISO_8859_1)
        System.arraycopy(bytes, 0, buf, offset, minOf(bytes.size, len))
    }

    private fun sha256(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    /** 小文件批包上传解包落盘 */
    @Test
    fun batchTarExtracted() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val entries = listOf(
            "msg/attach/a/Img/1_t.dat" to ByteArray(100) { 1 },
            "msg/attach/a/Img/2_t.dat" to ByteArray(200) { 2 },
            "cache/2026-01/x.bin" to ByteArray(50) { 3 },
        )
        val tar = buildTar(entries)
        val resp = client.post("/api/sync/files-batch") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_batch_1")
            header("X-Sha256", sha256(tar))
            header("X-Item-Count", entries.size.toString())
            contentType(ContentType.Application.OctetStream)
            setBody(tar)
        }
        assertEquals(HttpStatusCode.Created, resp.status, "批包应解包成功: ${resp.bodyAsText()}")
        assertTrue(resp.bodyAsText().contains("\"extracted\":3"), "应解出 3 个文件")
        val root = cfg.dataDir.resolve("accounts/wxid_batch_1/mirror")
        assertEquals(100, Files.size(root.resolve("msg/attach/a/Img/1_t.dat")))
        assertEquals(200, Files.size(root.resolve("msg/attach/a/Img/2_t.dat")))
        assertEquals(50, Files.size(root.resolve("cache/2026-01/x.bin")))
    }

    /** 母包 sha 不符拒绝 */
    @Test
    fun batchShaMismatchRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val tar = buildTar(listOf("x.txt" to ByteArray(10)))
        val resp = client.post("/api/sync/files-batch") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_batch_1")
            header("X-Sha256", "0".repeat(64))
            contentType(ContentType.Application.OctetStream)
            setBody(tar)
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
        assertTrue(!Files.exists(cfg.dataDir.resolve("accounts/wxid_batch_1/mirror/x.txt")), "校验失败不应落盘")
    }

    /** tar 内路径穿越条目被跳过(其余正常条目仍解出) */
    @Test
    fun batchTarPathTraversalSkipped() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val tar = buildTar(
            listOf(
                "../../evil.txt" to ByteArray(10),
                "ok.txt" to ByteArray(10),
            )
        )
        val resp = client.post("/api/sync/files-batch") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_batch_2")
            header("X-Sha256", sha256(tar))
            contentType(ContentType.Application.OctetStream)
            setBody(tar)
        }
        assertEquals(HttpStatusCode.Created, resp.status)
        assertTrue(resp.bodyAsText().contains("\"extracted\":1"), "穿越条目应被跳过: ${resp.bodyAsText()}")
        val mirror = cfg.dataDir.resolve("accounts/wxid_batch_2/mirror")
        assertTrue(Files.exists(mirror.resolve("ok.txt")))
        assertTrue(!Files.exists(cfg.dataDir.resolve("evil.txt")), "不得越界写出")
    }

    /** 非法账号拒绝 */
    @Test
    fun batchInvalidAccountRejected() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val tar = buildTar(listOf("x.txt" to ByteArray(1)))
        val resp = client.post("/api/sync/files-batch") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "../evil")
            contentType(ContentType.Application.OctetStream)
            setBody(tar)
        }
        assertEquals(HttpStatusCode.BadRequest, resp.status)
    }
}
