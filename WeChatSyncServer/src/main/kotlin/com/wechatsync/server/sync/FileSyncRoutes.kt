package com.wechatsync.server.sync

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.api.FileUploadResponse
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.HttpStatusCode
import io.ktor.server.request.header
import io.ktor.server.request.receiveChannel
import io.ktor.server.response.header
import io.ktor.server.response.respond
import io.ktor.server.routing.Route
import io.ktor.server.routing.head
import io.ktor.server.routing.post
import io.ktor.utils.io.core.readBytes
import io.ktor.utils.io.readRemaining
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.Serializable
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap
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
    // 每 uploadId 一把组装锁(客户端串行传片,锁仅防并发到达)
    val chunkLocks = ConcurrentHashMap<String, Mutex>()
    val uploadsDir = layout.dataDir.resolve("uploads")
    // 启动清理:超过 24 小时未完成的分片目录 + mirror 下上传临时文件残留
    runCatching {
        if (Files.isDirectory(uploadsDir)) {
            Files.list(uploadsDir).use { s ->
                s.filter { Files.isDirectory(it) }.forEach { dir ->
                    runCatching {
                        val age = System.currentTimeMillis() - Files.getLastModifiedTime(dir).toMillis()
                        if (age > 24 * 3600_000L) deleteRecursively(dir)
                    }
                }
            }
        }
        val mirrorRoot = layout.mirrorDir("").parent
        if (mirrorRoot != null && Files.isDirectory(mirrorRoot)) {
            Files.walk(mirrorRoot, 8).use { s ->
                s.filter { Files.isRegularFile(it) }
                    .filter { val n = it.fileName.toString(); n.contains(".uploading.") || n.contains(".assembling.") }
                    .forEach { f ->
                        runCatching {
                            val age = System.currentTimeMillis() - Files.getLastModifiedTime(f).toMillis()
                            if (age > 24 * 3600_000L) Files.deleteIfExists(f)
                        }
                    }
            }
        }
    }
    chunkLocks.clear() // 清理后残留锁全部失效

    /**
     * HEAD /api/sync/files:断点续传进度查询(仅读,无副作用)。
     *
     * 请求头 `X-Upload-Id`;响应头 `X-Chunk-Received` 为已落分片索引的逗号分隔列表。
     * 客户端据此跳过已传分片——原实现中断后从 index=0 全量重传。
     * 未携带该头的客户端不带该头,行为不变。
     */
    head("/files") {
        val uploadId = call.request.header("X-Upload-Id")?.trim()
        if (uploadId.isNullOrEmpty() || !StorageLayout.UPLOAD_ID_PATTERN.matches(uploadId)) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少或非法 X-Upload-Id"))
            return@head
        }
        val chunkDir = uploadsDir.resolve(uploadId).normalize()
        if (!chunkDir.startsWith(uploadsDir.normalize())) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法分片路径"))
            return@head
        }
        val received: List<Int> = runCatching {
            if (!Files.isDirectory(chunkDir)) {
                emptyList<Int>()
            } else {
                Files.list(chunkDir).use { stream -> stream.toList() }
                    .mapNotNull { it.fileName.toString().removeSuffix(".part").toIntOrNull() }
                    .sorted()
            }
        }.getOrDefault(emptyList<Int>())
        call.response.header("X-Chunk-Received", received.joinToString(","))
        call.respond(HttpStatusCode.NoContent)
    }

    post("/files") {
        val account = call.request.header("X-Account")?.trim().orEmpty()
        // 客户端对 X-Path 做 URL 编码(中文文件名处理);解码失败时按原值处理
        val rawPath = call.request.header("X-Path")?.trim().orEmpty()
        val relPath = runCatching {
            java.net.URLDecoder.decode(rawPath, Charsets.UTF_8.name())
        }.getOrDefault(rawPath)
        if (account.isEmpty() || relPath.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 X-Account 或 X-Path"))
            return@post
        }
        if (!StorageLayout.isValidAccount(account)) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法账号标识"))
            return@post
        }
        val target = resolveTarget(layout, account, relPath)
        if (target == null) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法相对路径"))
            return@post
        }

        val expectedSha = call.request.header("X-Sha256")?.trim()?.lowercase().orEmpty()
        val mtime = runCatching { call.request.header("X-Mtime")?.let(Instant::parse) }.getOrNull()

        // ---- 分片模式(X-Upload-Id 存在时)----
        val uploadId = call.request.header("X-Upload-Id")?.trim()
        if (!uploadId.isNullOrEmpty()) {
            if (!StorageLayout.UPLOAD_ID_PATTERN.matches(uploadId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法分片上传 ID"))
                return@post
            }
            val chunkIndex = call.request.header("X-Chunk-Index")?.trim()?.toIntOrNull()
            val chunkTotal = call.request.header("X-Chunk-Total")?.trim()?.toIntOrNull()
            if (chunkIndex == null || chunkTotal == null || chunkIndex < 0 || chunkTotal <= 0 || chunkIndex >= chunkTotal) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("分片索引或总数非法"))
                return@post
            }
            if (chunkIndex >= 4096) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("分片数超限"))
                return@post
            }
            if (!Files.isDirectory(uploadsDir.resolve(uploadId))) {
                chunkLocks.remove(uploadId) // 分片已清理,回收残留锁
            }
            val lock = chunkLocks.computeIfAbsent(uploadId) { Mutex() }
            lock.withLock {
                val chunkDir = uploadsDir.resolve(uploadId).normalize()
                if (!chunkDir.startsWith(uploadsDir.normalize())) {
                    call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法分片路径"))
                    return@post
                }
                chunkDir.createDirectories()
                val partFile = chunkDir.resolve("$chunkIndex.part")
                var partSize = 0L
                partFile.outputStream().use { out ->
                    val channel = call.receiveChannel()
                    while (!channel.isClosedForRead) {
                        val packet = channel.readRemaining(64 * 1024) ?: break
                        val chunk = packet.readBytes()
                        if (chunk.isEmpty()) break
                        partSize += chunk.size
                        if (partSize > MAX_CHUNK_SIZE) {
                            out.flush()
                            throw TooLargeBodyException("分片超过上限")
                        }
                        out.write(chunk)
                    }
                }
                log.info("分片落片 uploadId={} index={}/{} size={}", uploadId, chunkIndex, chunkTotal, partSize)

                if (chunkIndex != chunkTotal - 1) {
                    call.respond(HttpStatusCode.Accepted, ChunkAccepted(uploadId, chunkIndex))
                    return@post
                }

                // ---- 末片:按序组装 + SHA-256 校验 + 落最终目标(含 keys 转存)----
                val missing = (0 until chunkTotal).firstOrNull { !Files.isRegularFile(chunkDir.resolve("$it.part")) }
                if (missing != null) {
                    call.respond(HttpStatusCode.BadRequest, ErrorResponse("分片缺失 index=$missing"))
                    return@post
                }
                val totalParts = (0 until chunkTotal).sumOf { Files.size(chunkDir.resolve("$it.part")) }
                if (totalParts > MAX_FILE_SIZE) {
                    runCatching { deleteRecursively(chunkDir) }
                    chunkLocks.remove(uploadId)
                    call.respond(HttpStatusCode.PayloadTooLarge, ErrorResponse("文件超过上限"))
                    return@post
                }
                target.parent?.createDirectories()
                val tmp = target.resolveSibling("${target.fileName}.assembling.${java.util.UUID.randomUUID()}")
                var totalSize = 0L
                tmp.outputStream().use { out ->
                    for (i in 0 until chunkTotal) {
                        Files.copy(chunkDir.resolve("$i.part"), out)
                        totalSize += Files.size(chunkDir.resolve("$i.part"))
                    }
                }
                val actualSha = sha256Of(tmp)
                if (expectedSha.isNotEmpty() && !MessageDigest.isEqual(expectedSha.toByteArray(), actualSha.toByteArray())) {
                    Files.deleteIfExists(tmp)
                    runCatching { deleteRecursively(chunkDir) }
                    chunkLocks.remove(uploadId)
                    call.respond(HttpStatusCode.BadRequest, ErrorResponse("SHA-256 校验失败,期望 $expectedSha,实际 $actualSha"))
                    return@post
                }
                Files.move(tmp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
                if (mtime != null) {
                    runCatching { Files.setLastModifiedTime(target, FileTime.from(mtime)) }
                }
                runCatching { deleteRecursively(chunkDir) }
                chunkLocks.remove(uploadId)
                log.info("分片组装完成 uploadId={} chunks={} target={} size={}", uploadId, chunkTotal, relPath, totalSize)
                call.respond(HttpStatusCode.Created, FileUploadResponse(relPath, totalSize, actualSha))
            }
            return@post
        }

        // ---- 整文件模式 ----
        target.parent?.createDirectories()

        // 流式落盘 + 边写边算 SHA-256,内存 O(64KB)
        val digest = MessageDigest.getInstance("SHA-256")
        val tmp = target.resolveSibling("${target.fileName}.uploading.${java.util.UUID.randomUUID()}")
        var size = 0L
        var moved = false
        try {
            tmp.outputStream().use { out ->
                val channel = call.receiveChannel()
                while (!channel.isClosedForRead) {
                    val packet = channel.readRemaining(64 * 1024) ?: break
                    val chunk = packet.readBytes()
                    if (chunk.isEmpty()) break
                    out.write(chunk)
                    digest.update(chunk)
                    size += chunk.size
                    if (size > MAX_FILE_SIZE) {
                        out.flush()
                        throw TooLargeBodyException("文件超过上限")
                    }
                }
            }
            val actualSha = digest.digest().joinToString("") { "%02x".format(it) }

            if (expectedSha.isNotEmpty() && !MessageDigest.isEqual(expectedSha.toByteArray(), actualSha.toByteArray())) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("SHA-256 校验失败,期望 $expectedSha,实际 $actualSha"))
                return@post
            }

            Files.move(tmp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
            moved = true
        if (mtime != null) {
            runCatching { Files.setLastModifiedTime(target, FileTime.from(mtime)) }
        }
        log.info("文件镜像落盘 account={} path={} size={} sha256={}", account, relPath, size, actualSha)
        call.respond(HttpStatusCode.Created, FileUploadResponse(relPath, size, actualSha))
        } finally {
            if (!moved) Files.deleteIfExists(tmp)
        }
    }
}

/** 目标落点:keys/ 前缀 → 密钥专区;其余 → mirror 镜像(均防穿越) */
private fun resolveTarget(layout: StorageLayout, account: String, relPath: String): Path? {
    val normalized = relPath.replace('\\', '/').trim('/')
    if (normalized.isEmpty()) return null
    val parts = normalized.split('/')
    if (parts.any { it == ".." || it.isEmpty() || it == "." }) return null

    if (parts.size >= 3 && parts[0] == "keys") {
        if (!StorageLayout.isValidAccount(parts[1])) return null
        val dir = layout.keysDir(parts[1])
        var target = dir
        for (seg in parts.subList(2, parts.size)) target = target.resolve(seg)
        return target.normalize().takeIf { it.startsWith(dir) }
    }
    var target = layout.mirrorDir(account)
    for (seg in parts) target = target.resolve(seg)
    return target.normalize().takeIf { it.startsWith(layout.mirrorDir(account)) }
}

private fun sha256Of(path: Path): String {
    val digest = MessageDigest.getInstance("SHA-256")
    Files.newInputStream(path).use { ins ->
        val buf = ByteArray(64 * 1024)
        while (true) {
            val n = ins.read(buf)
            if (n <= 0) break
            digest.update(buf, 0, n)
        }
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}

private fun deleteRecursively(dir: Path) {
    if (!Files.isDirectory(dir)) return
    Files.walk(dir).use { s ->
        s.sorted(Comparator.reverseOrder()).forEach { Files.deleteIfExists(it) }
    }
}

@Serializable
data class ChunkAccepted(val uploadId: String, val chunkIndex: Int)

private const val MAX_FILE_SIZE = 2L * 1024 * 1024 * 1024   // 整文件上限 2GB
private const val MAX_CHUNK_SIZE = 256L * 1024 * 1024       // 单片上限 256MB

/** 请求体超限:由 StatusPages 转为 413 */
class TooLargeBodyException(message: String) : RuntimeException(message)
