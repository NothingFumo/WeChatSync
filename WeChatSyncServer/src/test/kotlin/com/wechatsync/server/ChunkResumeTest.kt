package com.wechatsync.server

import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.head
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
import io.ktor.http.HttpStatusCode
import io.ktor.server.testing.testApplication
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 断点续传：客户端上传前先 `HEAD /api/sync/files` 拿已落分片，跳过已传部分。
 * 原实现中断后从 index=0 全量重传。
 */
class ChunkResumeTest {

    private fun testConfig(): ServerConfig {
        val tmp = Files.createTempDirectory("wcss-chunk")
        return ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to tmp.toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
    }

    private fun io.ktor.client.request.HttpRequestBuilder.auth() {
        header("Authorization", "Bearer test-token-123")
    }

    private suspend fun io.ktor.client.HttpClient.pushChunk(
        uploadId: String,
        index: Int,
        total: Int,
        payload: ByteArray,
    ) = post("/api/sync/files") {
        auth()
        header("X-Account", "wxid_test")
        header("X-Path", "msg/attach/a/Img/1_t.dat")
        header("X-Upload-Id", uploadId)
        header("X-Chunk-Index", index.toString())
        header("X-Chunk-Total", total.toString())
        setBody(payload)
    }

    @Test
    fun `HEAD 返回已落分片索引`() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val uploadId = "a1b2c3d4-1024"

        assertEquals(HttpStatusCode.Accepted, client.pushChunk(uploadId, 0, 3, ByteArray(16) { 1 }).status)
        assertEquals(HttpStatusCode.Accepted, client.pushChunk(uploadId, 1, 3, ByteArray(16) { 2 }).status)

        val head = client.head("/api/sync/files") {
            auth()
            header("X-Upload-Id", uploadId)
        }
        assertEquals(HttpStatusCode.NoContent, head.status)
        assertEquals("0,1", head.headers["X-Chunk-Received"], "应报告已落的两片")
    }

    @Test
    fun `未知上传 ID 返回空进度而不是报错`() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val head = client.head("/api/sync/files") {
            auth()
            header("X-Upload-Id", "neveruploaded-1")
        }
        assertEquals(HttpStatusCode.NoContent, head.status)
        assertEquals("", head.headers["X-Chunk-Received"])
    }

    @Test
    fun `非法上传 ID 被拒绝`() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val head = client.head("/api/sync/files") {
            auth()
            header("X-Upload-Id", "../etc/passwd")
        }
        assertEquals(HttpStatusCode.BadRequest, head.status)
    }

    @Test
    fun `组装完成后进度清空`() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val uploadId = "f00dbabe-32"

        // 两片：0 与末片 1，末片触发组装
        assertEquals(HttpStatusCode.Accepted, client.pushChunk(uploadId, 0, 2, ByteArray(16) { 1 }).status)
        val done = client.pushChunk(uploadId, 1, 2, ByteArray(16) { 2 })
        assertEquals(HttpStatusCode.Created, done.status)

        val head = client.head("/api/sync/files") {
            auth()
            header("X-Upload-Id", uploadId)
        }
        assertEquals("", head.headers["X-Chunk-Received"], "组装后分片目录已删除")
    }
}
