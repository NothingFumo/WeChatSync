package com.wechatsync.server.sync

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.api.FileUploadResponse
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
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.time.Instant
import kotlin.io.path.createDirectories
import kotlin.io.path.outputStream

/**
 * POST /api/sync/files:文件原样镜像上传(流式)。
 *
 * 请求:octet-stream 字节流,X-* 头携带元数据:
 * - X-Account:wxid
 * - X-Path:相对 xwechat_files/<wxid> 的路径(正斜杠)
 * - X-Content-Type:内容类型(镜像按 kind 分类,供媒体路由索引)
 * - X-Sha256:客户端计算的 SHA-256(服务端流式校验,不符返回 400)
 * - X-Mtime:UTC ISO8601 最后修改时间(可选,落盘时回写)
 *
 * 响应 201:{"path","size","sha256"}。流式边写边算,内存占用与文件大小无关。
 */
fun Route.fileSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    val log = LoggerFactory.getLogger("FileSyncRoutes")

    post("/files") {
        val account = call.request.header("X-Account")?.trim().orEmpty()
        val relPath = call.request.header("X-Path")?.trim().orEmpty()
        if (account.isEmpty() || relPath.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 X-Account 或 X-Path"))
            return@post
        }
        val target = layout.resolveMirrorTarget(account, relPath)
        if (target == null) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法相对路径"))
            return@post
        }

        val expectedSha = call.request.header("X-Sha256")?.trim()?.lowercase().orEmpty()
        val mtime = runCatching { call.request.header("X-Mtime")?.let(Instant::parse) }.getOrNull()

        target.parent?.createDirectories()

        // 流式落盘 + 边写边算 SHA-256,内存 O(64KB)
        val digest = MessageDigest.getInstance("SHA-256")
        val tmp = target.resolveSibling("${target.fileName}.uploading")
        var size = 0L
        tmp.outputStream().use { out ->
            val channel = call.receiveChannel()
            while (!channel.isClosedForRead) {
                val packet = channel.readRemaining(64 * 1024) ?: break
                val chunk = packet.readBytes()
                if (chunk.isEmpty()) break
                out.write(chunk)
                digest.update(chunk)
                size += chunk.size
            }
        }
        val actualSha = digest.digest().joinToString("") { "%02x".format(it) }

        if (expectedSha.isNotEmpty() && !MessageDigest.isEqual(
                expectedSha.toByteArray(),
                actualSha.toByteArray(),
            )
        ) {
            Files.deleteIfExists(tmp)
            call.respond(
                HttpStatusCode.BadRequest,
                ErrorResponse("SHA-256 校验失败,期望 $expectedSha,实际 $actualSha"),
            )
            return@post
        }

        Files.move(tmp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
        if (mtime != null) {
            runCatching { Files.setLastModifiedTime(target, FileTime.from(mtime)) }
        }
        log.info("文件镜像落盘 account={} path={} size={} sha256={}", account, relPath, size, actualSha)
        call.respond(HttpStatusCode.Created, FileUploadResponse(relPath, size, actualSha))
    }
}
