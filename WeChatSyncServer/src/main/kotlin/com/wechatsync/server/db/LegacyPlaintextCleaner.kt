package com.wechatsync.server.db

import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import org.slf4j.LoggerFactory

/**
 * 启动时清理历史遗留的**明文**重建库。
 *
 * 加密库文件头是 SQLCipher 的随机盐，只有历史明文库以 `SQLite format 3\0` 开头；
 * 因此按文件头识别，避免误删新库。
 */
object LegacyPlaintextCleaner {
    private val log = LoggerFactory.getLogger("LegacyPlaintextCleaner")
    private val PLAIN_HEADER = "SQLite format 3\u0000".toByteArray(Charsets.US_ASCII)

    fun purge(layout: StorageLayout): Int {
        if (!Files.isDirectory(layout.accountsDir)) return 0
        var removed = 0
        runCatching {
            Files.walk(layout.accountsDir).use { stream ->
                stream.filter { Files.isRegularFile(it) && it.fileName.toString().endsWith(".sqlite") }
                    .forEach { path ->
                        val header = runCatching {
                            Files.newInputStream(path).use { it.readNBytes(PLAIN_HEADER.size) }
                        }.getOrNull() ?: return@forEach
                        if (header.contentEquals(PLAIN_HEADER)) {
                            runCatching {
                                Files.deleteIfExists(path)
                                removed++
                            }.onFailure { e -> log.warn("清理明文库失败 {}: {}", path, e.message) }
                        }
                    }
            }
        }.onFailure { e -> log.warn("扫描明文库失败: {}", e.message) }
        if (removed > 0) log.info("已清理 {} 个历史明文重建库（加密库不受影响）", removed)
        return removed
    }
}
