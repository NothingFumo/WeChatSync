package com.wechatsync.server.sync

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.api.FileUploadResponse
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.HttpStatusCode
import io.ktor.server.application.ApplicationCall
import io.ktor.server.request.header
import io.ktor.server.request.receiveChannel
import io.ktor.server.response.header
import io.ktor.server.response.respond
import io.ktor.server.routing.Route
import io.ktor.server.routing.head
import io.ktor.server.routing.post
import io.ktor.utils.io.ByteReadChannel
import io.ktor.utils.io.core.readBytes
import io.ktor.utils.io.readRemaining
import kotlinx.serialization.Serializable
import java.time.Instant

/**
 * POST /api/sync/files：文件原样镜像 + 分片断点续传 + keys/ 前缀转存密钥专区。
 * 路由只解析 header 并映射状态码；锁、临时文件、SHA 校验、路径沙箱与上限归 FileLandingModule。
 */
fun Route.fileSyncRoutes(
    layout: StorageLayout,
    landing: FileLandingModule,
) {
    head("/files") {
        when (val progress = landing.receivedChunks(call.request.header("X-Upload-Id"))) {
            is ChunkProgress.Reported -> {
                call.response.header("X-Chunk-Received", progress.received.joinToString(","))
                call.respond(HttpStatusCode.NoContent)
            }
            is ChunkProgress.Rejected ->
                call.respond(HttpStatusCode.BadRequest, ErrorResponse(progress.message))
        }
    }

    post("/files") {
        val account = call.request.header("X-Account").orEmpty()
        val rawPath = call.request.header("X-Path").orEmpty()
        val expectedSha = call.request.header("X-Sha256").orEmpty()
        val mtime = runCatching { call.request.header("X-Mtime")?.let(Instant::parse) }.getOrNull()
        val uploadId = call.request.header("X-Upload-Id")?.trim()
        val channel = call.receiveChannel()
        val outcome = if (!uploadId.isNullOrEmpty()) {
            landing.landChunk(
                account = account,
                rawRelativePath = rawPath,
                expectedSha256 = expectedSha,
                mtime = mtime,
                uploadIdRaw = uploadId,
                chunkIndex = call.request.header("X-Chunk-Index")?.trim()?.toIntOrNull(),
                chunkTotal = call.request.header("X-Chunk-Total")?.trim()?.toIntOrNull(),
            ) { readNextChunk(channel) }
        } else {
            landing.landWhole(account, rawPath, expectedSha, mtime) { readNextChunk(channel) }
        }
        respondLanding(call, outcome)
    }
}

internal suspend fun respondLanding(call: ApplicationCall, outcome: FileLandingOutcome) {
    when (outcome) {
        is FileLandingOutcome.FileCreated ->
            call.respond(HttpStatusCode.Created, FileUploadResponse(outcome.relativePath, outcome.size, outcome.sha256))
        is FileLandingOutcome.ChunkAccepted ->
            call.respond(HttpStatusCode.Accepted, ChunkAccepted(outcome.uploadId, outcome.chunkIndex))
        is FileLandingOutcome.BatchCreated ->
            call.respond(HttpStatusCode.Created, BatchResp(outcome.extracted, outcome.totalBytes))
        is FileLandingOutcome.Rejected -> {
            val status = if (outcome.tooLarge) HttpStatusCode.PayloadTooLarge else HttpStatusCode.BadRequest
            call.respond(status, ErrorResponse(outcome.message))
        }
    }
}

internal suspend fun readNextChunk(channel: ByteReadChannel): ByteArray? {
    while (!channel.isClosedForRead) {
        val packet = channel.readRemaining(64 * 1024) ?: return null
        val bytes = packet.readBytes()
        if (bytes.isNotEmpty()) return bytes
    }
    return null
}

@Serializable
data class ChunkAccepted(val uploadId: String, val chunkIndex: Int)

/** 请求体超限：由 StatusPages 转为 413 */
class TooLargeBodyException(message: String) : RuntimeException(message)
