package com.wechatsync.server.sync

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.HttpStatusCode
import io.ktor.server.request.header
import io.ktor.server.request.receiveChannel
import io.ktor.server.response.respond
import io.ktor.server.routing.Route
import io.ktor.server.routing.post
import io.ktor.utils.io.core.readBytes
import io.ktor.utils.io.readRemaining
import kotlinx.serialization.Serializable
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.security.MessageDigest

/**
 * POST /api/sync/files-batch:小文件 tar 批包上传(大量小文件场景,降低请求数)。
 *
 * 请求:octet-stream 为 ustar tar 字节流,头元数据:
 * - X-Account:wxid(白名单校验)
 * - X-Sha256:整包 SHA-256(服务端校验,不符 400)
 * - X-Item-Count:包内文件数(可选,用于日志)
 * - X-Batch:批标识(可选,幂等辅助)
 *
 * 服务端解包落盘 mirror/<wxid>/<relpath>,条目路径防穿越,单文件 ≤1GB、整包 ≤256MB。
 * 响应 201:{"extracted","totalBytes"}。
 */
fun Route.batchSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    val log = LoggerFactory.getLogger("BatchSyncRoutes")

    post("/files-batch") {
        val account = call.request.header("X-Account")?.trim().orEmpty()
        if (!StorageLayout.isValidAccount(account)) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法账号标识"))
            return@post
        }
        val expectedSha = call.request.header("X-Sha256")?.trim()?.lowercase().orEmpty()
        val itemCount = call.request.header("X-Item-Count")?.toIntOrNull()

        // 整包流式读入 + 算 sha(母包 ≤256MB 上限,内存可接受)
        val digest = MessageDigest.getInstance("SHA-256")
        val buf = java.io.ByteArrayOutputStream()
        val channel = call.receiveChannel()
        val chunkBuf = ByteArray(64 * 1024)
        while (!channel.isClosedForRead) {
            val packet = channel.readRemaining(64 * 1024) ?: break
            val chunk = packet.readBytes()
            if (chunk.isEmpty()) break
            buf.write(chunk)
            digest.update(chunk)
            if (buf.size() > MAX_BATCH_SIZE) {
                call.respond(HttpStatusCode.PayloadTooLarge, ErrorResponse("批包超过上限"))
                return@post
            }
        }
        val data = buf.toByteArray()
        val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
        if (expectedSha.isNotEmpty() && !MessageDigest.isEqual(expectedSha.toByteArray(), actualSha.toByteArray())) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("批包 SHA-256 校验失败"))
            return@post
        }

        val mirrorRoot = layout.mirrorDir(account)
        val result = TarExtractor.extract(
            data = data,
            root = mirrorRoot,
            maxEntrySize = MAX_ENTRY_SIZE,
            maxTotalBytes = MAX_BATCH_SIZE,
        )
        log.info(
            "批包解包 account={} items={} extracted={} totalBytes={} sha={}",
            account, itemCount ?: -1, result.extracted, result.totalBytes, actualSha,
        )
        call.respond(HttpStatusCode.Created, BatchResp(result.extracted, result.totalBytes))
    }
}

@Serializable
data class BatchResp(val extracted: Int, val totalBytes: Long)

private const val MAX_BATCH_SIZE = 256L * 1024 * 1024   // 整包上限 256MB
private const val MAX_ENTRY_SIZE = 1L * 1024 * 1024 * 1024 // 单文件上限 1GB
