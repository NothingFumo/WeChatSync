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
import kotlinx.serialization.Serializable
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlin.io.path.createDirectories
import kotlin.io.path.outputStream

/**
 * POST /api/sync/files:文件原样镜像上传(流式)。
 *
 * 请求:octet-stream 字节流,元数据经 X-* 头传递。兼容两套头名(客户端历史写法 + 契约新写法):
 * - X-Account / X-Account-Id:wxid
 * - X-Path / X-Relative-Path:相对路径(正斜杠)
 * - X-Sha256:整体文件 SHA-256(小写 hex,服务端校验)
 * - X-Mtime / X-Last-Write-Time-Utc:UTC ISO8601 最后修改时间(可选)
 * - X-Content-Kind:内容类型(可选;key 或 keys/ 前缀路径 → 密钥专区)
 *
 * 分片协议(客户端 >4MB 文件):头 X-Upload-Id + X-Chunk-Index + X-Chunk-Total,
 * 每片独立请求;服务器按 uploadId/index 落片,末片到达时按序组装 + SHA-256 校验后落最终目标,
 * 成功即清理分片区。同 uploadId 重复片覆盖写(幂等),组装后目标已存在且校验通过则直接返回成功。
 *
 * 密钥转存:相对路径以 keys/ 开头(keys/<wxid>/<时间戳>.txt)→ 落密钥专区 accounts/<wxid>/keys/,
 * 与 /api/sync/keys 端点同一落点(版本化,追加不覆盖)。
 *
 * 响应:整文件 201 {path,size,sha256};分片非末片 202 {uploadId,chunkIndex};末片 201。
 */
fun Route.fileSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    val log = LoggerFactory.getLogger("FileSyncRoutes")
    // 每 uploadId 一把组装锁(客户端串行传片,锁仅防并发到达)
    val chunkLocks = ConcurrentHashMap<String, Mutex>()
    val uploadsDir = layout.dataDir.resolve("uploads")

    post("/files") {
        val account = call.request.header("X-Account")?.takeIf { it.isNotBlank() }
            ?: call.request.header("X-Account-Id")?.trim().orEmpty()
        val relPath = call.request.header("X-Path")?.takeIf { it.isNotBlank() }
            ?: call.request.header("X-Relative-Path")?.trim().orEmpty()
        if (account.isEmpty() || relPath.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少账号或路径头(X-Account/X-Path)"))
            return@post
        }

        val expectedSha = call.request.header("X-Sha256")?.trim()?.lowercase().orEmpty()
        val mtime = runCatching {
            (call.request.header("X-Mtime") ?: call.request.header("X-Last-Write-Time-Utc"))
                ?.let(Instant::parse)
        }.getOrNull()

        // 目标落点:keys/ 前缀 → 密钥专区;其余 → mirror 镜像
        val target = resolveTarget(layout, account, relPath)
        if (target == null) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法相对路径"))
            return@post
        }

        // ---- 分片模式 ----
        val uploadId = call.request.header("X-Upload-Id")?.trim()
        if (!uploadId.isNullOrEmpty()) {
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
            val lock = chunkLocks.computeIfAbsent(uploadId) { Mutex() }
            lock.withLock {
                val chunkDir = uploadsDir.resolve(uploadId)
                chunkDir.createDirectories()
                val partFile = chunkDir.resolve("$chunkIndex.part")
                var size = 0L
                partFile.outputStream().use { out ->
                    val channel = call.receiveChannel()
                    while (!channel.isClosedForRead) {
                        val packet = channel.readRemaining(64 * 1024) ?: break
                        val chunk = packet.readBytes()
                        if (chunk.isEmpty()) break
                        out.write(chunk)
                        size += chunk.size
                    }
                }
                log.info("分片落片 uploadId={} index={}/{} size={}", uploadId, chunkIndex, chunkTotal, size)

                if (chunkIndex != chunkTotal - 1) {
                    call.respond(HttpStatusCode.Accepted, ChunkAccepted(uploadId, chunkIndex))
                    return@post
                }

                // ---- 末片:按序组装 + 校验 + 落最终目标 ----
                val missing = (0 until chunkTotal).firstOrNull { !Files.isRegularFile(chunkDir.resolve("$it.part")) }
                if (missing != null) {
                    call.respond(HttpStatusCode.BadRequest, ErrorResponse("分片缺失 index=$missing"))
                    return@post
                }
                target.parent?.createDirectories()
                val tmp = target.resolveSibling("${target.fileName}.assembling")
                val digest = MessageDigest.getInstance("SHA-256")
                var totalSize = 0L
                tmp.outputStream().use { out ->
                    for (i in 0 until chunkTotal) {
                        Files.copy(chunkDir.resolve("$i.part"), out)
                        totalSize += Files.size(chunkDir.resolve("$i.part"))
                    }
                }
                // 组装后再算整体 sha(边写边算需要顺序重读;简单起见对 tmp 重读计算)
                Files.newInputStream(tmp).use { ins ->
                    val buf = ByteArray(64 * 1024)
                    while (true) {
                        val n = ins.read(buf)
                        if (n <= 0) break
                        digest.update(buf, 0, n)
                    }
                }
                val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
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

        // ---- 整文件模式(流式落盘 + 边写边算)----
        target.parent?.createDirectories()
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
        // keys/<wxid>/<file>
        val wxid = parts[1]
        val fileName = parts.subList(2, parts.size).joinToString("/")
        if (fileName.isEmpty()) return null
        val dir = layout.keysDir(wxid)
        var target = dir
        for (seg in parts.subList(2, parts.size)) target = target.resolve(seg)
        return target.normalize().takeIf { it.startsWith(dir) }
    }
    var target = layout.mirrorDir(account)
    for (seg in parts) target = target.resolve(seg)
    return target.normalize().takeIf { it.startsWith(layout.mirrorDir(account)) }
}

private fun deleteRecursively(dir: Path) {
    if (!Files.isDirectory(dir)) return
    Files.walk(dir).use { s ->
        s.sorted(Comparator.reverseOrder()).forEach { Files.deleteIfExists(it) }
    }
}

@Serializable
data class ChunkAccepted(val uploadId: String, val chunkIndex: Int)
