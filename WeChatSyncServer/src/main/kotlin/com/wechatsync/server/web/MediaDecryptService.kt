package com.wechatsync.server.web

import java.nio.file.Files
import java.nio.file.Path
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.slf4j.LoggerFactory

/**
 * 图片解密服务:磁盘缓存 + 单飞(single-flight)合并 + 有界线程池。
 *
 * - 命中缓存直接返回(重复浏览 O(1));
 * - 未命中时同 md5 的并发请求共享一个解密任务(避免重复解密);
 * - 解密在线程池执行(限并发,不阻塞 Ktor 事件循环);
 * - 解密结果写回 media-cache,后续请求命中缓存。
 */
class MediaDecryptService(private val cacheRoot: Path) {

    private val log = LoggerFactory.getLogger("MediaDecryptService")
    private val inFlight = ConcurrentHashMap<String, CompletableFuture<ByteArray?>>()
    private val executor = Executors.newFixedThreadPool(2) { r ->
        Thread(r, "media-decrypt").apply { isDaemon = true }
    }

    /**
     * 取解密图片字节。loader 为未命中缓存时的解密生产者(读 dat + 解密)。
     * @param wxid 账号(缓存按账号+md5 隔离)
     * @param md5  图片内容 md5(缓存键)
     * @param loader 解密逻辑,返回 null 表示解密失败/不支持
     */
    fun decryptCached(wxid: String, md5: String, loader: () -> ByteArray?): ByteArray? {
        val cacheFile = cacheFile(wxid, md5)
        if (Files.isRegularFile(cacheFile)) {
            return runCatching { Files.readAllBytes(cacheFile) }.getOrNull()
        }
        val key = "$wxid/$md5"
        val future = inFlight.computeIfAbsent(key) {
            CompletableFuture.supplyAsync(
                {
                    val data = try { loader() } catch (e: Exception) {
                        log.warn("图片解密失败 wxid={} md5={}: {}", wxid, md5, e.message)
                        null
                    }
                    if (data != null && data.isNotEmpty()) {
                        runCatching {
                            cacheFile.parent?.toFile()?.mkdirs()
                            Files.write(cacheFile, data)
                        }
                    }
                    data
                },
                executor,
            ).whenComplete { _, _ -> inFlight.remove(key) }
        }
        return try {
            future.get(30, TimeUnit.SECONDS)
        } catch (e: Exception) {
            log.warn("图片解密等待超时 wxid={} md5={}: {}", wxid, md5, e.message)
            null
        }
    }

    fun cacheFile(wxid: String, md5: String): Path =
        if (com.wechatsync.server.storage.StorageLayout.MD5_PATTERN.matches(md5)) cacheRoot.resolve(wxid).resolve("$md5.img")
        else cacheRoot.resolve(wxid).resolve("invalid.img")

    fun close() {
        executor.shutdownNow()
    }
}
