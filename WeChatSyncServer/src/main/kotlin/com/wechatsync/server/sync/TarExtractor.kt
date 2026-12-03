package com.wechatsync.server.sync

import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import org.slf4j.LoggerFactory
import kotlin.io.path.createDirectories

/**
 * 极简 ustar tar 解包器(仅支持普通文件与目录,无符号链接/硬链接/设备)。
 * 安全约束:
 * - 拒绝绝对路径、上级目录穿越、路径分隔符混淆;
 * - 仅接受 typeflag 0/5(文件/目录);目录以尾部 '/' 标识;
 * - 单文件与整包大小上限(防御解压炸弹);
 * - 解包目标强制前缀校验。
 *
 * tar 格式:512 字节头 + 数据(512 对齐);结尾两个空块。
 */
object TarExtractor {

    private val log = LoggerFactory.getLogger("TarExtractor")

    class TarEntry(val name: String, val size: Long, val typeFlag: Char)

    class TarResult(val extracted: Int, val totalBytes: Long)

    /**
     * 解包 tar 字节流到 root 目录,条目路径按 [entryNameResolver] 归并到账号相对路径。
     * @param maxEntrySize 单文件上限(0 表示不限制,由调用方传)
     * @param maxTotalBytes 整包解压总量上限
     */
    fun extract(
        data: ByteArray,
        root: Path,
        maxEntrySize: Long = 2L * 1024 * 1024 * 1024,
        maxTotalBytes: Long = 512L * 1024 * 1024,
    ): TarResult {
        var offset = 0L
        var extracted = 0
        var total = 0L
        var trailingEmpty = 0
        while (offset + 512 <= data.size) {
            val header = data.copyOfRange(offset.toInt(), (offset + 512).toInt())
            // 空块:两块连续空块表示结束
            if (header.all { it == 0.toByte() }) {
                trailingEmpty++
                if (trailingEmpty >= 2) break
                offset += 512
                continue
            }
            trailingEmpty = 0
            val size = parseOctal(data, (offset + 124).toInt(), 12) ?: return TarResult(extracted, total)
            val typeFlag = header[156].toInt().toChar()
            val nameBytes = header.copyOfRange(0, 100)
            val baseName = String(nameBytes, Charsets.UTF_8).trimEnd('\u0000', ' ')
            val prefix = String(header.copyOfRange(345, 500), Charsets.UTF_8).trimEnd('\u0000', ' ')
            val name = if (prefix.isEmpty()) baseName else "$prefix/$baseName"
            if (name.isEmpty()) { offset += 512; continue }

            when (typeFlag) {
                '0', '\u0000' -> { // 普通文件
                    if (size > maxEntrySize) {
                        log.warn("tar 条目超过单文件上限,跳过: {} size={}", name, size)
                        offset += 512 + align512(size)
                        continue
                    }
                    val safeName = resolveSafeName(name) ?: run {
                        log.warn("tar 条目非法路径,跳过: {}", name)
                        offset += 512 + align512(size)
                        continue
                    }
                    val totalAfter = total + size
                    if (totalAfter > maxTotalBytes) {
                        log.warn("tar 解压总量超限,中止: {}/{}", totalAfter, maxTotalBytes)
                        break
                    }
                    if (offset + 512 + size > data.size) break // 数据不足,截断
                    val content = data.copyOfRange((offset + 512).toInt(), (offset + 512 + size).toInt())
                    val target = root.resolve(safeName).normalize()
                    if (!target.startsWith(root)) {
                        log.warn("tar 条目越界,跳过: {}", name)
                        offset += 512 + align512(size)
                        continue
                    }
                    target.parent?.createDirectories()
                    Files.write(target, content)
                    // 写回 tar 中的 mtime(可选,跳过以保证精简)
                    total += size
                    extracted++
                    offset += 512 + align512(size)
                }
                '5' -> { // 目录
                    offset += 512
                }
                else -> {
                    // 符号链接/设备等一律跳过(防御)
                    log.warn("tar 不支持的条目类型,跳过: type={}", typeFlag)
                    offset += 512 + align512(size)
                }
            }
        }
        return TarResult(extracted, total)
    }

    private fun resolveSafeName(name: String): String? {
        val normalized = name.replace('\\', '/').trim('/')
        if (normalized.isEmpty()) return null
        val parts = normalized.split('/')
        if (parts.any { it == ".." || it == "." || it.isEmpty() }) return null
        return normalized
    }

    private fun align512(size: Long): Long = (size + 511) / 512 * 512

    /** tar 八进制字段(空格/0 填充);返回 null 表示字段非法 */
    private fun parseOctal(data: ByteArray, offset: Int, length: Int): Long? {
        val raw = data.copyOfRange(offset, offset + length)
        val text = String(raw, Charsets.ISO_8859_1).trimEnd('\u0000', ' ')
        if (text.isEmpty()) return 0L
        if (text.any { it !in '0'..'7' }) return null
        return text.toLongOrNull(8)
    }
}