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
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.time.Instant
import kotlin.io.path.createDirectories
import kotlin.io.path.outputStream

/**
 * POST /api/sync/files:文件原样镜像上传(流式,契约 v1 单一协议)。
 *
 * 请求:octet-stream 字节流,头元数据:
 * - X-Account:wxid
 * - X-Path:相对 xwechat_files/<wxid> 的路径(正斜杠)
 * - X-Sha256:整体文件 SHA-256(小写 hex,服务端流式校验,不符 400)
 * - X-Mtime:UTC ISO8601 最后修改时间(可选,落盘回写)
 * - X-Content-Kind:内容类型(可选,忽略)
 *
 * 落盘:data/accounts/<wxid>/mirror/<relpath>。单请求上传(不分片);
 * 密钥经本端点 keys/<wxid>/<时间戳>.txt 路径转存密钥专区(单一入口)。
 *
 * 响应 201:{"path","size","sha256"}。流式边写边算,内存 O(64KB)。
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
        val target = resolveTarget(layout, account, relPath)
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

        if (expectedSha.isNotEmpty() && !MessageDigest.isEqual(expectedSha.toByteArray(), actualSha.toByteArray())) {
            Files.deleteIfExists(tmp)
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("SHA-256 校验失败,期望 $expectedSha,实际 $actualSha"))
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

/** 目标落点:keys/ 前缀 → 密钥专区;其余 → mirror 镜像(均防穿越) */
private fun resolveTarget(layout: StorageLayout, account: String, relPath: String): Path? {
    val normalized = relPath.replace('\\', '/').trim('/')
    if (normalized.isEmpty()) return null
    val parts = normalized.split('/')
    if (parts.any { it == ".." || it.isEmpty() || it == "." }) return null

    if (parts.size >= 3 && parts[0] == "keys") {
        val dir = layout.keysDir(parts[1])
        var target = dir
        for (seg in parts.subList(2, parts.size)) target = target.resolve(seg)
        return target.normalize().takeIf { it.startsWith(dir) }
    }
    var target = layout.mirrorDir(account)
    for (seg in parts) target = target.resolve(seg)
    return target.normalize().takeIf { it.startsWith(layout.mirrorDir(account)) }
}
