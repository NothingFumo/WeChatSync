package com.wechatsync.server.sync

import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.request.header
import io.ktor.server.request.receiveChannel
import io.ktor.server.routing.Route
import io.ktor.server.routing.post
import kotlinx.serialization.Serializable

/**
 * POST /api/sync/files-batch：小文件 tar 批包上传。
 * 路由只解析 header；SHA 校验、上限、tar 解包与路径沙箱归 FileLandingModule。
 * 批包只解包到 mirror（keys 仍走 /files 单文件通道，见 ADR-0005）。
 */
fun Route.batchSyncRoutes(
    layout: StorageLayout,
    landing: FileLandingModule,
) {
    post("/files-batch") {
        val account = call.request.header("X-Account").orEmpty()
        val expectedSha = call.request.header("X-Sha256").orEmpty()
        val itemCount = call.request.header("X-Item-Count")?.toIntOrNull()
        val channel = call.receiveChannel()
        val outcome = landing.landBatch(account, expectedSha, itemCount) { readNextChunk(channel) }
        respondLanding(call, outcome)
    }
}

@Serializable
data class BatchResp(val extracted: Int, val totalBytes: Long)
