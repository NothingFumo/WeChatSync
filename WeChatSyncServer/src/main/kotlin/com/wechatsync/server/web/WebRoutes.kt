package com.wechatsync.server.web

import com.wechatsync.server.OkResponse
import com.wechatsync.server.api.ClientCommand
import com.wechatsync.server.api.ClientControlModule
import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.content.OutgoingContent
import io.ktor.utils.io.writeFully
import io.ktor.server.application.ApplicationCallPipeline
import io.ktor.server.request.header
import io.ktor.server.request.host
import io.ktor.server.request.port
import io.ktor.server.request.receive
import io.ktor.server.response.respond
import io.ktor.server.response.respondBytes
import io.ktor.server.routing.Route
import io.ktor.server.routing.get
import io.ktor.server.routing.post
import io.ktor.server.routing.intercept
import io.ktor.server.routing.route
import kotlinx.serialization.Serializable
import org.slf4j.LoggerFactory
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import kotlin.io.path.createDirectories

/**
 * 网页数据 API(/api/web/...),管理会话 token 认证(login/setup/status 除外):
 * - GET /api/web/accounts                    账号列表
 * - GET /api/web/{wxid}/sessions             会话列表
 * - GET /api/web/{wxid}/messages             消息分页(按 sort_seq 全局倒序)
 * - GET /api/web/{wxid}/contacts             联系人
 * - GET /api/web/{wxid}/moments              朋友圈(按 tid 倒序)
 * - GET /api/web/{wxid}/image                图片解密(imageXorKey/imageAesKey)
 * - GET /api/web/{wxid}/video                视频直流(未加密)
 * - GET /api/web/{wxid}/avatar               头像
 */
fun Route.webRoutes(
    auth: AdminAuth,
    config: ServerConfig,
    layout: StorageLayout,
    controlStore: ClientControlModule,
    replicaStore: ReplicaStore,
) {
    val log = LoggerFactory.getLogger("WebRoutes")
    val queries = WebQueries(layout, replicaStore)
    val keys = KeyReader(layout)
    val mediaCache = layout.dataDir.resolve("media-cache")
    val mediaDecrypt = MediaDecryptService(mediaCache)

    route("/api/web") {
        intercept(ApplicationCallPipeline.Call) {
            // login/setup/status 免认证
            val path = context.request.local.uri
            val exempt = path.endsWith("/login") || path.endsWith("/setup") || path.endsWith("/status")
            if (!exempt) {
                // {wxid} 账号白名单:防止路径穿越移出账号沙箱(与同步侧一致)
                val segments = path.trim('/').split('/')
                val wxid = if (segments.size >= 3 && segments[0] == "api" && segments[1] == "web") segments[2] else ""
                if (wxid != "accounts" && wxid != "clients" && wxid != "deploy" &&
                    !com.wechatsync.server.storage.StorageLayout.isValidAccount(wxid)) {
                    context.respond(HttpStatusCode.BadRequest, ErrorResponse("非法账号标识"))
                    finish()
                } else {
                    val token = context.request.header("Authorization")?.removePrefix("Bearer ")?.trim()
                        ?.takeIf { it.isNotEmpty() }
                        ?: context.request.cookies["wcs_session"]
                        ?: context.request.queryParameters["token"]
                    if (token == null || !auth.validateSession(token)) {
                        context.respond(HttpStatusCode.Unauthorized, ErrorResponse("未登录"))
                        finish()
                    }
                }
            }
        }

        get("/accounts") {
            call.respond(queries.accounts())
        }

        // ---- 客户端控制面管理 ----
        get("/clients") {
            call.respond(controlStore.clients())
        }

        post("/clients/{machineId}/command") {
            val machineId = call.parameters["machineId"] ?: ""
            if (!controlStore.isValidMachineId(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@post
            }
            val command = runCatching { call.receive<ClientCommand>() }.getOrNull()
            if (command == null || command.name.isBlank()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少指令"))
                return@post
            }
            controlStore.command(machineId, command, call.baseUrl())
            call.respond(OkResponse(true))
        }

        post("/deploy/token") {
            call.respond(controlStore.issueDeployCommand(call.baseUrl()))
        }

        get("/{wxid}/profile") {
            call.respond(queries.profile(call.parameters["wxid"] ?: ""))
        }

        get("/{wxid}/sessions") {
            val wxid = call.parameters["wxid"] ?: ""
            call.respond(queries.sessions(wxid))
        }

        get("/{wxid}/messages") {
            val wxid = call.parameters["wxid"] ?: ""
            val session = call.request.queryParameters["session"] ?: ""
            if (session.isEmpty()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 session 参数"))
                return@get
            }
            val before = call.request.queryParameters["before"]?.toLongOrNull()
            val limit = (call.request.queryParameters["limit"]?.toIntOrNull() ?: 50).coerceIn(1, 200)
            val revoke = call.request.queryParameters["revoke"]?.takeIf { it in setOf("marker", "original", "hide") } ?: "marker"
            call.respond(queries.messages(wxid, session, before, limit, revoke))
        }

        get("/{wxid}/search") {
            val wxid = call.parameters["wxid"] ?: ""
            val q = call.request.queryParameters["q"] ?: ""
            if (q.isBlank()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 q 参数"))
                return@get
            }
            val session = call.request.queryParameters["session"]
            val before = call.request.queryParameters["before"]?.toLongOrNull()
            val limit = (call.request.queryParameters["limit"]?.toIntOrNull() ?: 50).coerceIn(1, 200)
            val includeRevoked = call.request.queryParameters["includeRevoked"] == "true"
            val kind = call.request.queryParameters["kind"]
            val sender = call.request.queryParameters["sender"]
            val from = call.request.queryParameters["from"]?.toLongOrNull()
            val to = call.request.queryParameters["to"]?.toLongOrNull()
            call.respond(queries.search(wxid, q, session, before, limit, includeRevoked, kind, sender, from, to))
        }

        get("/{wxid}/contacts") {
            call.respond(queries.contacts(call.parameters["wxid"] ?: ""))
        }

        get("/{wxid}/moments") {
            val wxid = call.parameters["wxid"] ?: ""
            val before = call.request.queryParameters["before"]?.toLongOrNull()
            val limit = (call.request.queryParameters["limit"]?.toIntOrNull() ?: 20).coerceIn(1, 100)
            val q = call.request.queryParameters["q"]
            val author = call.request.queryParameters["author"]
            val from = call.request.queryParameters["from"]?.toLongOrNull()
            val to = call.request.queryParameters["to"]?.toLongOrNull()
            val kind = call.request.queryParameters["kind"]
            call.respond(queries.moments(wxid, before, limit, q, author, from, to, kind))
        }

        get("/{wxid}/moments/authors") {
            call.respond(queries.momentAuthors(call.parameters["wxid"] ?: ""))
        }

        // ---- 媒体 ----

        get("/{wxid}/image") {
            val wxid = call.parameters["wxid"] ?: ""
            val session = call.request.queryParameters["session"] ?: ""
            val md5 = call.request.queryParameters["md5"]?.lowercase() ?: ""
            val createTime = call.request.queryParameters["t"]?.toLongOrNull()
            if (session.isEmpty() || md5.isEmpty()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 session/md5"))
                return@get
            }
            if (!com.wechatsync.server.storage.StorageLayout.MD5_PATTERN.matches(md5)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 md5"))
                return@get
            }
            val accountKeys = keys.latest(wxid)
            if (accountKeys?.imageXorKey == null) {
                call.respond(HttpStatusCode.ServiceUnavailable, ErrorResponse("缺少图片解密密钥"))
                return@get
            }
            val decrypted = mediaDecrypt.decryptCached(wxid, md5) {
                val dat = queries.resolveImageDat(wxid, session, md5, createTime)
                    ?: return@decryptCached null
                val raw = runCatching { Files.readAllBytes(dat) }.getOrNull() ?: return@decryptCached null
                DatDecryptor.decrypt(raw, accountKeys.imageXorKey!!, accountKeys.imageAesKey)
            }
            if (decrypted == null) {
                val datExists = queries.resolveImageDat(wxid, session, md5, createTime) != null
                call.respond(
                    if (datExists) HttpStatusCode.UnsupportedMediaType else HttpStatusCode.NotFound,
                    ErrorResponse(if (datExists) "不支持的图片格式(wxgf 等)" else "图片文件未同步"),
                )
                return@get
            }
            val contentType = detectImageType(decrypted)
            call.response.headers.append("Cache-Control", "public, max-age=86400")
            call.respondBytes(decrypted, contentType ?: ContentType.Application.OctetStream)
        }

        get("/{wxid}/video") {
            val wxid = call.parameters["wxid"] ?: ""
            val md5 = call.request.queryParameters["md5"]?.lowercase() ?: ""
            val createTime = call.request.queryParameters["t"]?.toLongOrNull()
            if (md5.isEmpty()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 md5"))
                return@get
            }
            if (!com.wechatsync.server.storage.StorageLayout.MD5_PATTERN.matches(md5)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 md5"))
                return@get
            }
            val file = queries.resolveVideoFile(wxid, md5, createTime)
                ?: run {
                    call.respond(HttpStatusCode.NotFound, ErrorResponse("视频文件未同步"))
                    return@get
                }
            call.respond(object : OutgoingContent.WriteChannelContent() {
                override val contentType = ContentType.Video.MP4
                override val contentLength: Long? = Files.size(file)
                override suspend fun writeTo(channel: io.ktor.utils.io.ByteWriteChannel) {
                    Files.newInputStream(file).use { ins ->
                        val buf = ByteArray(64 * 1024)
                        while (true) {
                            val n = ins.read(buf)
                            if (n <= 0) break
                            channel.writeFully(buf, 0, n)
                        }
                    }
                }
            })
        }

        get("/{wxid}/avatar") {
            val wxid = call.parameters["wxid"] ?: ""
            val user = call.request.queryParameters["user"]?.trim()
            val md5 = call.request.queryParameters["md5"]
            if (user.isNullOrEmpty() && md5.isNullOrEmpty()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 user/md5"))
                return@get
            }
            val avatarBytes = queries.avatarBytes(wxid, user, md5)
                ?: run {
                    call.respond(HttpStatusCode.NotFound, ErrorResponse("头像未找到"))
                    return@get
                }
            call.response.headers.append("Cache-Control", "public, max-age=86400")
            call.respondBytes(avatarBytes, detectImageType(avatarBytes) ?: ContentType.Image.JPEG)
        }

        // 朋友圈媒体代理：直链校验微信 UA（带 Referer 会返回占位图），由服务端拉取并落盘缓存
        get("/{wxid}/sns-media") {
            val raw = call.request.queryParameters["url"]?.trim().orEmpty()
            val uri = runCatching { java.net.URI(raw) }.getOrNull()
            if (uri == null || uri.scheme?.lowercase() != "https" || !isAllowedSnsHost(uri.host)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法的朋友圈媒体地址"))
                return@get
            }
            val cacheDir = mediaCache.resolve("sns")
            cacheDir.createDirectories()
            val key = sha256Hex(raw)
            val cached = cacheDir.resolve(key)
            var payload = if (Files.isRegularFile(cached)) {
                runCatching { Files.readAllBytes(cached) }.getOrNull()
            } else null
            if (payload == null) {
                payload = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    fetchSnsMedia(uri)?.also { data ->
                        runCatching {
                            val tmp = cacheDir.resolve("$key.tmp")
                            Files.write(tmp, data)
                            Files.move(tmp, cached, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE)
                        }
                    }
                }
            }
            if (payload == null) {
                call.respond(HttpStatusCode.BadGateway, ErrorResponse("朋友圈媒体下载失败"))
                return@get
            }
            call.response.headers.append("Cache-Control", "public, max-age=86400")
            call.respondBytes(
                payload,
                detectImageType(payload) ?: detectVideoType(payload) ?: ContentType.Application.OctetStream,
            )
        }
    }
}


private val snsHttpClient: java.net.http.HttpClient = java.net.http.HttpClient.newBuilder()
    .connectTimeout(java.time.Duration.ofSeconds(10))
    .followRedirects(java.net.http.HttpClient.Redirect.NORMAL)
    .build()

private const val SNS_USER_AGENT = "MicroMessenger Client"

private const val SNS_MAX_BYTES = 32L * 1024 * 1024

/** 朋友圈媒体只允许腾讯内容域，避免代理变成开放 SSRF。 */
private fun isAllowedSnsHost(host: String?): Boolean {
    val h = host?.lowercase() ?: return false
    return h == "qq.com" || h.endsWith(".qq.com") ||
        h == "qpic.cn" || h.endsWith(".qpic.cn") ||
        h == "weixin.qq.com" || h.endsWith(".weixin.qq.com")
}

/** 朋友圈直链要求 MicroMessenger Client UA，且不能带 Referer；失败或超限返回 null。 */
private fun fetchSnsMedia(uri: java.net.URI): ByteArray? = runCatching {
    val request = java.net.http.HttpRequest.newBuilder(uri)
        .timeout(java.time.Duration.ofSeconds(30))
        .header("User-Agent", SNS_USER_AGENT)
        .header("Accept", "*/*")
        .GET()
        .build()
    val response = snsHttpClient.send(request, java.net.http.HttpResponse.BodyHandlers.ofInputStream())
    if (response.statusCode() !in 200..299) return null
    response.body().use { input ->
        val out = java.io.ByteArrayOutputStream()
        val buffer = ByteArray(64 * 1024)
        var total = 0L
        while (true) {
            val read = input.read(buffer)
            if (read < 0) break
            total += read
            if (total > SNS_MAX_BYTES) return null
            out.write(buffer, 0, read)
        }
        out.toByteArray()
    }
}.getOrNull()

private fun detectVideoType(data: ByteArray): ContentType? = when {
    data.size >= 12 &&
        data[4] == 'f'.code.toByte() && data[5] == 't'.code.toByte() &&
        data[6] == 'y'.code.toByte() && data[7] == 'p'.code.toByte() -> ContentType.Video.MP4
    data.size >= 4 &&
        data[0] == 0x1A.toByte() && data[1] == 0x45.toByte() &&
        data[2] == 0xDF.toByte() && data[3] == 0xA3.toByte() -> ContentType("video", "webm")
    else -> null
}

private fun sha256Hex(text: String): String =
    java.security.MessageDigest.getInstance("SHA-256")
        .digest(text.toByteArray(Charsets.UTF_8))
        .joinToString("") { "%02x".format(it) }

private fun detectImageType(data: ByteArray): ContentType? = when {
    data.size >= 3 && data[0] == 0xFF.toByte() && data[1] == 0xD8.toByte() && data[2] == 0xFF.toByte() ->
        ContentType.Image.JPEG
    data.size >= 8 && data[0] == 0x89.toByte() && data[1] == 0x50.toByte() && data[2] == 0x4E.toByte() && data[3] == 0x47.toByte() ->
        ContentType.Image.PNG
    data.size >= 6 && data[0] == 0x47.toByte() && data[1] == 0x49.toByte() && data[2] == 0x46.toByte() ->
        ContentType.Image.GIF
    data.size >= 12 && data[0] == 0x52.toByte() && data[1] == 0x49.toByte() && data[2] == 0x46.toByte() && data[3] == 0x46.toByte() ->
        ContentType("image", "webp") // RIFF....WEBP
    else -> null
}

@Serializable
data class WebLoginRequest(val password: String)

/** 由请求推导外部可达基址（默认端口省略）。 */
private fun io.ktor.server.application.ApplicationCall.baseUrl(): String {
    val scheme = request.local.scheme
    val host = request.host()
    val port = request.port()
    return if ((scheme == "http" && port == 80) || (scheme == "https" && port == 443)) {
        "$scheme://$host"
    } else {
        "$scheme://$host:$port"
    }
}
