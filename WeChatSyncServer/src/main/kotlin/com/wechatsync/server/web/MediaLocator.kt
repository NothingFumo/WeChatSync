package com.wechatsync.server.web

import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import java.nio.file.Path
import java.util.Locale

/**
 * 媒体资产定位 module：只回答“文件在哪”（图片 dat / 视频文件 / 头像），
 * 不读内容也不解密——解密由 [MediaDecryptService] 负责，路由只做传输。
 */
class MediaLocator(
    private val layout: StorageLayout,
    private val replicaStore: ReplicaStore,
) {
    /** 图片:mirror/msg/attach/{sessionMd5}/{yyyy-MM}/Img/{md5}.dat,优先高清,回退缩略图 */
    fun resolveImageDat(wxid: String, session: String, md5: String, createTime: Long?): Path? {
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val sessionDir = md5Hex(session)
        val month = createTime?.let { java.time.Instant.ofEpochSecond(it).toString().substring(0, 7) }
        val base = layout.mirrorDir(wxid).resolve("msg/attach/$sessionDir")
        val candidates = mutableListOf<Path>()
        if (month != null) {
            candidates.add(base.resolve("$month/Img/$md5.dat"))
            candidates.add(base.resolve("$month/Img/${md5}_t.dat"))
        }
        candidates.add(base.resolve("Img/$md5.dat"))
        for (p in candidates) if (Files.isRegularFile(p)) return p
        return scanForDat(base, md5)
    }

    /** 视频:mirror/msg/video/{yyyy-MM}/{md5}.mp4(未加密) */
    fun resolveVideoFile(wxid: String, md5: String, createTime: Long?): Path? {
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val base = layout.mirrorDir(wxid).resolve("msg/video")
        val month = createTime?.let { java.time.Instant.ofEpochSecond(it).toString().substring(0, 7) }
        val candidates = mutableListOf<Path>()
        if (month != null) candidates.add(base.resolve("$month/$md5.mp4"))
        candidates.add(base.resolve("$md5.mp4"))
        for (p in candidates) if (Files.isRegularFile(p)) return p
        return null
    }

    /** 头像:mirror/temp/head_image/{md5}(无扩展名) */
    fun resolveAvatar(wxid: String, md5: String?): Path? {
        if (md5.isNullOrBlank()) return null
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val base = layout.mirrorDir(wxid).resolve("temp/head_image")
        val exact = base.resolve(md5)
        if (Files.isRegularFile(exact)) return exact
        for (ext in listOf(".jpg", ".png", ".jpeg")) {
            val p = base.resolve("$md5$ext")
            if (Files.isRegularFile(p)) return p
        }
        return null
    }

    /**
     * 头像字节：优先 head_image.db 的 image_buffer（按 username，来自行级同步的 BLOB），
     * 回退 temp/head_image 下的缓存文件（按 md5）。
     */
    fun avatarBytes(wxid: String, username: String?, md5: String?): ByteArray? {
        if (!username.isNullOrBlank()) {
            replicaStore.openRead(wxid, "db_storage/head_image/head_image.db")?.use { conn ->
                val blob = runCatching {
                    conn.queryOne(
                        "SELECT image_buffer FROM head_image WHERE username = ? LIMIT 1",
                        listOf(username),
                    )?.get("image_buffer") as? ByteArray
                }.getOrNull()
                if (blob != null && blob.isNotEmpty()) return blob
            }
        }
        val file = resolveAvatar(wxid, md5) ?: return null
        return runCatching { Files.readAllBytes(file) }.getOrNull()
    }

    private fun scanForDat(root: Path, md5: String): Path? {
        if (!Files.isDirectory(root)) return null
        return runCatching {
            Files.walk(root, 4).use { s ->
                s.filter { Files.isRegularFile(it) }
                    .filter { it.fileName.toString().lowercase(Locale.ROOT).startsWith(md5) }
                    .findFirst().orElse(null)
            }
        }.getOrNull()
    }

    private fun md5Hex(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
