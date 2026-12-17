package com.wechatsync.server.sync

import com.wechatsync.server.storage.StorageLayout
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.time.Instant
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import kotlin.io.path.createDirectories
import kotlin.io.path.outputStream

/** 一次落盘操作的结果；路由只把它映射为 HTTP 状态与响应 DTO。 */
sealed class FileLandingOutcome {
    data class FileCreated(val relativePath: String, val size: Long, val sha256: String) : FileLandingOutcome()
    data class ChunkAccepted(val uploadId: String, val chunkIndex: Int) : FileLandingOutcome()
    data class BatchCreated(val extracted: Int, val totalBytes: Long) : FileLandingOutcome()
    data class Rejected(val message: String, val tooLarge: Boolean = false) : FileLandingOutcome()
}

sealed class ChunkProgress {
    data class Reported(val received: List<Int>) : ChunkProgress()
    data class Rejected(val message: String) : ChunkProgress()
}

/**
 * 文件落盘 module：拥有整文件流式落盘、分片断点续传与组装、批包解包、SHA-256 校验、
 * 路径沙箱（mirror 与 keys 分流）、临时文件生命周期、分片锁表与启动清理。
 * 路由只解析 header 并映射状态码；实现可经 suspend 读取函数直接测试。
 */
class FileLandingModule(private val layout: StorageLayout) {
    private val log = LoggerFactory.getLogger("FileLandingModule")
    private val chunkLocks = ConcurrentHashMap<String, Mutex>()
    private val uploadsDir = layout.dataDir.resolve("uploads")

    /** 启动清理：清理超过 24 小时未完成的分片目录与 mirror 下残留临时文件；由 Application 显式调用。 */
    fun startupCleanup() {
        runCatching {
            if (Files.isDirectory(uploadsDir)) {
                Files.list(uploadsDir).use { s ->
                    s.filter { Files.isDirectory(it) }.forEach { dir ->
                        runCatching {
                            val age = System.currentTimeMillis() - Files.getLastModifiedTime(dir).toMillis()
                            if (age > CLEANUP_AGE_MS) deleteRecursively(dir)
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
                                if (age > CLEANUP_AGE_MS) Files.deleteIfExists(f)
                            }
                        }
                }
            }
        }
        chunkLocks.clear() // 清理后残留锁全部失效
    }

    /** HEAD /api/sync/files：已落分片索引。 */
    fun receivedChunks(rawUploadId: String?): ChunkProgress {
        val uploadId = rawUploadId?.trim()
        if (uploadId.isNullOrEmpty() || !StorageLayout.UPLOAD_ID_PATTERN.matches(uploadId)) {
            return ChunkProgress.Rejected("缺少或非法 X-Upload-Id")
        }
        val chunkDir = uploadsDir.resolve(uploadId).normalize()
        if (!chunkDir.startsWith(uploadsDir.normalize())) {
            return ChunkProgress.Rejected("非法分片路径")
        }
        val received: List<Int> = runCatching {
            if (!Files.isDirectory(chunkDir)) {
                emptyList<Int>()
            } else {
                Files.list(chunkDir).use { stream -> stream.toList() }
                    .mapNotNull { it.fileName.toString().removeSuffix(".part").toIntOrNull() }
                    .sorted()
            }
        }.getOrDefault(emptyList())
        return ChunkProgress.Reported(received)
    }

    /** 整文件（含 keys/ 前缀 → 密钥专区）：流式落盘并校验 SHA-256。 */
    suspend fun landWhole(
        account: String,
        rawRelativePath: String,
        expectedSha256: String,
        mtime: Instant?,
        readChunk: suspend () -> ByteArray?,
    ): FileLandingOutcome {
        val resolved = when (val target = resolve(account, rawRelativePath)) {
            is TargetResolution.Resolved -> target
            is TargetResolution.Rejected -> return FileLandingOutcome.Rejected(target.message)
        }
        val normalizedSha = normalizeSha(expectedSha256)
        val target = resolved.target
        target.parent?.createDirectories()

        val digest = MessageDigest.getInstance("SHA-256")
        val tmp = target.resolveSibling("${target.fileName}.uploading.${UUID.randomUUID()}")
        var size = 0L
        var moved = false
        try {
            tmp.outputStream().use { out ->
                while (true) {
                    val chunk = readChunk() ?: break
                    if (chunk.isEmpty()) continue
                    out.write(chunk)
                    digest.update(chunk)
                    size += chunk.size
                    if (size > MAX_FILE_SIZE) {
                        return FileLandingOutcome.Rejected("文件超过上限", tooLarge = true)
                    }
                }
            }
            val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
            if (normalizedSha.isNotEmpty() && !shaEquals(normalizedSha, actualSha)) {
                return FileLandingOutcome.Rejected("SHA-256 校验失败,期望 $normalizedSha,实际 $actualSha")
            }
            Files.move(tmp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
            moved = true
            if (mtime != null) {
                runCatching { Files.setLastModifiedTime(target, FileTime.from(mtime)) }
            }
            log.info("文件镜像落盘 account={} path={} size={} sha256={}", resolved.account, resolved.relativePath, size, actualSha)
            return FileLandingOutcome.FileCreated(resolved.relativePath, size, actualSha)
        } finally {
            if (!moved) runCatching { Files.deleteIfExists(tmp) }
        }
    }

    /** 分片上传：非末片落 .part；末片按序组装、校验 SHA 并原子移动到最终目标。 */
    suspend fun landChunk(
        account: String,
        rawRelativePath: String,
        expectedSha256: String,
        mtime: Instant?,
        uploadIdRaw: String,
        chunkIndex: Int?,
        chunkTotal: Int?,
        readChunk: suspend () -> ByteArray?,
    ): FileLandingOutcome {
        val resolved = when (val target = resolve(account, rawRelativePath)) {
            is TargetResolution.Resolved -> target
            is TargetResolution.Rejected -> return FileLandingOutcome.Rejected(target.message)
        }
        val uploadId = uploadIdRaw.trim()
        if (uploadId.isEmpty() || !StorageLayout.UPLOAD_ID_PATTERN.matches(uploadId)) {
            return FileLandingOutcome.Rejected("非法分片上传 ID")
        }
        if (chunkIndex == null || chunkTotal == null || chunkIndex < 0 || chunkTotal <= 0 || chunkIndex >= chunkTotal) {
            return FileLandingOutcome.Rejected("分片索引或总数非法")
        }
        if (chunkIndex >= 4096) {
            return FileLandingOutcome.Rejected("分片数超限")
        }
        if (!Files.isDirectory(uploadsDir.resolve(uploadId))) {
            chunkLocks.remove(uploadId) // 分片已清理，回收残留锁
        }
        val lock = chunkLocks.computeIfAbsent(uploadId) { Mutex() }
        return lock.withLock {
            val chunkDir = uploadsDir.resolve(uploadId).normalize()
            if (!chunkDir.startsWith(uploadsDir.normalize())) {
                return@withLock FileLandingOutcome.Rejected("非法分片路径")
            }
            chunkDir.createDirectories()
            val partFile = chunkDir.resolve("$chunkIndex.part")
            var partSize = 0L
            var tooLarge = false
            partFile.outputStream().use { out ->
                while (true) {
                    val chunk = readChunk() ?: break
                    if (chunk.isEmpty()) continue
                    partSize += chunk.size
                    if (partSize > MAX_CHUNK_SIZE) {
                        tooLarge = true
                        break
                    }
                    out.write(chunk)
                }
            }
            if (tooLarge) {
                runCatching { Files.deleteIfExists(partFile) }
                return@withLock FileLandingOutcome.Rejected("分片超过上限", tooLarge = true)
            }
            log.info("分片落片 uploadId={} index={}/{} size={}", uploadId, chunkIndex, chunkTotal, partSize)

            if (chunkIndex != chunkTotal - 1) {
                return@withLock FileLandingOutcome.ChunkAccepted(uploadId, chunkIndex)
            }

            val missing = (0 until chunkTotal).firstOrNull { !Files.isRegularFile(chunkDir.resolve("$it.part")) }
            if (missing != null) {
                return@withLock FileLandingOutcome.Rejected("分片缺失 index=$missing")
            }
            val totalParts = (0 until chunkTotal).sumOf { Files.size(chunkDir.resolve("$it.part")) }
            if (totalParts > MAX_FILE_SIZE) {
                runCatching { deleteRecursively(chunkDir) }
                chunkLocks.remove(uploadId)
                return@withLock FileLandingOutcome.Rejected("文件超过上限", tooLarge = true)
            }

            resolved.target.parent?.createDirectories()
            val tmp = resolved.target.resolveSibling("${resolved.target.fileName}.assembling.${UUID.randomUUID()}")
            var totalSize = 0L
            tmp.outputStream().use { out ->
                for (i in 0 until chunkTotal) {
                    Files.copy(chunkDir.resolve("$i.part"), out)
                    totalSize += Files.size(chunkDir.resolve("$i.part"))
                }
            }
            val actualSha = sha256Of(tmp)
            val normalizedSha = normalizeSha(expectedSha256)
            if (normalizedSha.isNotEmpty() && !shaEquals(normalizedSha, actualSha)) {
                runCatching { Files.deleteIfExists(tmp) }
                runCatching { deleteRecursively(chunkDir) }
                chunkLocks.remove(uploadId)
                return@withLock FileLandingOutcome.Rejected("SHA-256 校验失败,期望 $normalizedSha,实际 $actualSha")
            }
            Files.move(tmp, resolved.target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
            if (mtime != null) {
                runCatching { Files.setLastModifiedTime(resolved.target, FileTime.from(mtime)) }
            }
            runCatching { deleteRecursively(chunkDir) }
            chunkLocks.remove(uploadId)
            log.info("分片组装完成 uploadId={} chunks={} target={} size={}", uploadId, chunkTotal, resolved.relativePath, totalSize)
            FileLandingOutcome.FileCreated(resolved.relativePath, totalSize, actualSha)
        }
    }

    /** tar 批包：只解包到 mirror（keys 仍走单文件通道）；整包 SHA 校验与大小上限在 module 内。 */
    suspend fun landBatch(
        account: String,
        expectedSha256: String,
        itemCount: Int?,
        readChunk: suspend () -> ByteArray?,
    ): FileLandingOutcome {
        val accountName = account.trim()
        if (!StorageLayout.isValidAccount(accountName)) {
            return FileLandingOutcome.Rejected("非法账号标识")
        }
        val digest = MessageDigest.getInstance("SHA-256")
        val buf = java.io.ByteArrayOutputStream()
        while (true) {
            val chunk = readChunk() ?: break
            if (chunk.isEmpty()) continue
            buf.write(chunk)
            digest.update(chunk)
            if (buf.size() > MAX_BATCH_SIZE) {
                return FileLandingOutcome.Rejected("批包超过上限", tooLarge = true)
            }
        }
        val data = buf.toByteArray()
        val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
        val normalizedSha = normalizeSha(expectedSha256)
        if (normalizedSha.isNotEmpty() && !shaEquals(normalizedSha, actualSha)) {
            return FileLandingOutcome.Rejected("批包 SHA-256 校验失败")
        }
        val mirrorRoot = layout.mirrorDir(accountName)
        val result = TarExtractor.extract(
            data = data,
            root = mirrorRoot,
            maxEntrySize = MAX_ENTRY_SIZE,
            maxTotalBytes = MAX_BATCH_SIZE,
        )
        log.info(
            "批包解包 account={} items={} extracted={} totalBytes={} sha={}",
            accountName, itemCount ?: -1, result.extracted, result.totalBytes, actualSha,
        )
        return FileLandingOutcome.BatchCreated(result.extracted, result.totalBytes)
    }

    private sealed class TargetResolution {
        data class Resolved(val account: String, val relativePath: String, val target: Path) : TargetResolution()
        data class Rejected(val message: String) : TargetResolution()
    }

    private fun resolve(rawAccount: String, rawRelativePath: String): TargetResolution {
        val account = rawAccount.trim()
        // 客户端对 X-Path 做 URL 编码(中文文件名处理);解码失败时按原值处理
        val rawPath = rawRelativePath.trim()
        val relPath = runCatching {
            java.net.URLDecoder.decode(rawPath, Charsets.UTF_8.name())
        }.getOrDefault(rawPath)
        if (account.isEmpty() || relPath.isEmpty()) {
            return TargetResolution.Rejected("缺少 X-Account 或 X-Path")
        }
        if (!StorageLayout.isValidAccount(account)) {
            return TargetResolution.Rejected("非法账号标识")
        }
        val target = resolveTarget(layout, account, relPath)
            ?: return TargetResolution.Rejected("非法相对路径")
        return TargetResolution.Resolved(account, relPath, target)
    }

    /** 目标落点：keys/ 前缀 → 密钥专区；其余 → mirror 镜像（均防穿越） */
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

    private fun normalizeSha(sha: String): String = sha.trim().lowercase()

    private fun shaEquals(expected: String, actual: String): Boolean =
        MessageDigest.isEqual(expected.toByteArray(), actual.toByteArray())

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

    private companion object {
        private const val MAX_FILE_SIZE = 2L * 1024 * 1024 * 1024
        private const val MAX_CHUNK_SIZE = 256L * 1024 * 1024
        private const val MAX_BATCH_SIZE = 256L * 1024 * 1024
        private const val MAX_ENTRY_SIZE = 1L * 1024 * 1024 * 1024
        private const val CLEANUP_AGE_MS = 24 * 3600_000L
    }
}
