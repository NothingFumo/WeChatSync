package com.wechatsync.server.web

import com.wechatsync.server.OkResponse
import com.wechatsync.server.api.ClientCommand
import com.wechatsync.server.api.ClientControlStore
import com.wechatsync.server.api.DeployCommandResponse
import com.wechatsync.server.api.DeployTokenStore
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
    controlStore: ClientControlStore,
    deployTokenStore: DeployTokenStore,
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
            if (!ClientControlStore.MACHINE_ID.matches(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@post
            }
            val command = runCatching { call.receive<ClientCommand>() }.getOrNull()
            if (command == null || command.name.isBlank()) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少指令"))
                return@post
            }
            // redeploy：在线机器下发指令；离线（心跳过期/无心跳）挂起，由引导任务拉取
            if (command.name.equals("redeploy", ignoreCase = true)) {
                val heartbeat = controlStore.heartbeat(machineId)
                val online = heartbeat != null &&
                    System.currentTimeMillis() - heartbeat.receivedAt < 120_000L
                if (!online) {
                    controlStore.setPendingDeploy(machineId)
                    call.respond(OkResponse(true))
                    return@post
                }
            }
            // redeploy 指令由服务器自动附带一次性安装 URL，网页只需下发指令
            val effective = if (command.name.equals("redeploy", ignoreCase = true) && command.url.isNullOrBlank()) {
                val (token, _) = deployTokenStore.issue()
                ClientCommand(command.name, call.baseUrl() + "/api/deploy/install.ps1?t=" + token)
            } else {
                command
            }
            controlStore.enqueue(machineId, effective)
            call.respond(OkResponse(true))
        }

        post("/deploy/token") {
            val (token, expiresAt) = deployTokenStore.issue()
            val base = call.baseUrl()
            val command = "powershell -NoProfile -ExecutionPolicy Bypass -Command " +
                "\"iwr '$base/api/deploy/install.ps1?t=$token' -UseBasicParsing | iex\""
            call.respond(DeployCommandResponse(command = command, expiresAt = expiresAt))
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
            call.respond(queries.search(wxid, q, session, before, limit, includeRevoked))
        }

        get("/{wxid}/contacts") {
            call.respond(queries.contacts(call.parameters["wxid"] ?: ""))
        }

        get("/{wxid}/moments") {
            val wxid = call.parameters["wxid"] ?: ""
            val before = call.request.queryParameters["before"]?.toLongOrNull()
            val limit = (call.request.queryParameters["limit"]?.toIntOrNull() ?: 20).coerceIn(1, 100)
            call.respond(queries.moments(wxid, before, limit))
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
            val md5 = call.request.queryParameters["md5"]
            val file = queries.resolveAvatar(wxid, md5)
                ?: run {
                    call.respond(HttpStatusCode.NotFound, ErrorResponse("头像未找到"))
                    return@get
                }
            call.response.headers.append("Cache-Control", "public, max-age=86400")
            val avatarBytes = runCatching { Files.readAllBytes(file) }.getOrNull()
            if (avatarBytes == null) {
                call.respond(HttpStatusCode.NotFound, ErrorResponse("头像读取失败"))
                return@get
            }
            call.respondBytes(avatarBytes, ContentType.Image.JPEG)
        }
    }
}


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
