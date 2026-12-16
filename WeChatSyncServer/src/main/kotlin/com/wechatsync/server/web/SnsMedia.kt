package com.wechatsync.server.web

import java.io.ByteArrayOutputStream
import java.net.URI
import java.net.http.HttpClient
import java.net.http.HttpRequest
import java.net.http.HttpResponse
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.security.MessageDigest
import java.time.Duration
import kotlin.io.path.createDirectories

sealed interface SnsMediaResult {
    data class Bytes(val payload: ByteArray) : SnsMediaResult
    object InvalidUrl : SnsMediaResult
    object Failed : SnsMediaResult
}

/**
 * 朋友圈媒体代理的 seam：合法 URL 判定、白名单、UA、大小上限、落盘缓存都在实现里。
 * 生产实现 [HttpSnsMediaFetcher] 走 HTTP；测试可注入 fake adapter。
 */
interface SnsMediaFetcher {
    fun fetch(url: String): SnsMediaResult
}

class HttpSnsMediaFetcher(private val cacheRoot: Path) : SnsMediaFetcher {
    private val client = HttpClient.newBuilder()
        .connectTimeout(Duration.ofSeconds(10))
        .followRedirects(HttpClient.Redirect.NORMAL)
        .build()

    override fun fetch(url: String): SnsMediaResult {
        val uri = runCatching { URI(url) }.getOrNull() ?: return SnsMediaResult.InvalidUrl
        if (uri.scheme?.lowercase() != "https" || !isAllowedHost(uri.host)) return SnsMediaResult.InvalidUrl

        runCatching { cacheRoot.createDirectories() }
        val cached = cacheRoot.resolve(sha256Hex(url))
        if (Files.isRegularFile(cached)) {
            val hit = runCatching { Files.readAllBytes(cached) }.getOrNull()
            if (hit != null) return SnsMediaResult.Bytes(hit)
        }

        val payload = runCatching {
            val request = HttpRequest.newBuilder(uri)
                .timeout(Duration.ofSeconds(30))
                .header("User-Agent", USER_AGENT)
                .header("Accept", "*/*")
                .GET()
                .build()
            val response = client.send(request, HttpResponse.BodyHandlers.ofInputStream())
            if (response.statusCode() !in 200..299) return@runCatching null
            response.body().use { input ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(64 * 1024)
                var total = 0L
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    total += read
                    if (total > MAX_BYTES) return@runCatching null
                    out.write(buffer, 0, read)
                }
                out.toByteArray()
            }
        }.getOrNull() ?: return SnsMediaResult.Failed

        runCatching {
            val tmp = cacheRoot.resolve("${cached.fileName}.tmp")
            Files.write(tmp, payload)
            Files.move(tmp, cached, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
        }
        return SnsMediaResult.Bytes(payload)
    }

    private fun sha256Hex(text: String): String =
        MessageDigest.getInstance("SHA-256")
            .digest(text.toByteArray(Charsets.UTF_8))
            .joinToString("") { "%02x".format(it) }

    companion object {
        const val USER_AGENT = "MicroMessenger Client"
        const val MAX_BYTES = 32L * 1024 * 1024

        /** 朋友圈媒体只允许腾讯内容域，避免代理变成开放 SSRF。 */
        fun isAllowedHost(host: String?): Boolean {
            val h = host?.lowercase() ?: return false
            return h == "qq.com" || h.endsWith(".qq.com") ||
                h == "qpic.cn" || h.endsWith(".qpic.cn") ||
                h == "weixin.qq.com" || h.endsWith(".weixin.qq.com")
        }
    }
}
