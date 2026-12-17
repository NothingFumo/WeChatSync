package com.wechatsync.server

import com.wechatsync.server.api.ClientControlModule
import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.api.clientRoutes
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.web.KeyReader
import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.auth.AdminSessionModule

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.sync.FileLandingModule
import com.wechatsync.server.sync.TooLargeBodyException
import com.wechatsync.server.sync.syncRoutes

import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.web.webRoutes
import io.ktor.http.HttpStatusCode
import io.ktor.server.application.ApplicationCallPipeline
import io.ktor.serialization.kotlinx.json.json
import io.ktor.server.application.Application
import io.ktor.server.application.install
import io.ktor.server.engine.embeddedServer
import io.ktor.server.netty.Netty
import io.ktor.server.plugins.calllogging.CallLogging
import io.ktor.server.plugins.contentnegotiation.ContentNegotiation
import io.ktor.server.plugins.statuspages.StatusPages
import io.ktor.server.request.header
import io.ktor.server.request.httpMethod
import io.ktor.server.request.receive
import io.ktor.server.response.respond
import io.ktor.server.response.respondText
import io.ktor.server.routing.get
import io.ktor.server.routing.intercept
import io.ktor.server.routing.post
import io.ktor.server.routing.route
import io.ktor.server.routing.routing
import io.ktor.server.http.content.default
import io.ktor.server.http.content.staticResources
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import org.slf4j.LoggerFactory

fun main() {
    val config = ServerConfig.load()
    val log = LoggerFactory.getLogger("WeChatSyncServer")
    if (config.setupToken != null) {
        log.info("首次启动:网页端初始化地址 http://<host>:${config.port}/#/setup (一次性 token: ${config.setupToken})")
    } else {
        log.info("管理密码已设置,网页端登录 http://<host>:${config.port}/")
    }
    if (config.syncTokenFresh) {
        log.info("同步 API Bearer token(仅本次显示,已持久化于 server.properties): ${config.syncToken}")
    } else {
        log.info("同步 API Bearer token 已持久化,见 data/server.properties")
    }
    embeddedServer(Netty, port = config.port, host = config.host, module = { module(config) }).start(wait = true)
}

fun Application.module(config: ServerConfig = ServerConfig.load()) {
    val log = LoggerFactory.getLogger("WeChatSyncServer")
    val auth = AdminAuth(config)
    val adminSession = AdminSessionModule(auth)

    val layout = StorageLayout(config.dataDir)
    val fileLanding = FileLandingModule(layout)
    fileLanding.startupCleanup()
    val replicaStore = ReplicaStore(layout) { wxid -> KeyReader(layout).latest(wxid)?.dbKey }

    replicaStore.recoverDirtyFts()
    val controlStore = ClientControlModule()
    java.nio.file.Files.createDirectories(layout.dataDir.resolve("deploy"))
    com.wechatsync.server.db.LegacyPlaintextCleaner.purge(layout)

    install(CallLogging) {
        format { call ->
            val uri = call.request.local.uri.substringBefore('?')
            "${call.request.httpMethod.value} $uri"
        }
    }
    install(ContentNegotiation) {
        json(Json { ignoreUnknownKeys = true })
    }
    install(StatusPages) {
        exception<TooLargeBodyException> { call, _ ->
            call.respond(HttpStatusCode.PayloadTooLarge, ErrorResponse("请求体超过上限"))
        }
        exception<Throwable> { call, cause ->
            log.error("请求处理异常: ${call.request.local.uri}", cause)
            call.respond(HttpStatusCode.InternalServerError, ErrorResponse("internal error"))
        }
    }

    routing {

        get("/api/health") {
            call.respondText("ok")
        }

        // ---- 网页端认证 ----
        post("/api/web/login") {
            val ip = call.request.local.remoteHost
            val body = runCatching { call.receive<LoginRequest>() }.getOrNull()
            if (body == null) {
                call.respond(HttpStatusCode.Unauthorized, ErrorResponse("密码错误"))
                return@post
            }
            when (val outcome = adminSession.login(ip, body.username, body.password, body.remember)) {
                is AdminSessionModule.LoginOutcome.Success -> {
                    call.response.headers.append(
                        "Set-Cookie",
                        adminSession.cookieHeader(
                            outcome.token,
                            outcome.ttlSeconds,
                            call.request.local.scheme == "https",
                        ),
                    )
                    call.respond(OkResponse(true))
                }
                AdminSessionModule.LoginOutcome.RateLimited ->
                    call.respond(HttpStatusCode.TooManyRequests, ErrorResponse("尝试过于频繁,请稍后再试"))
                AdminSessionModule.LoginOutcome.Busy ->
                    call.respond(HttpStatusCode.TooManyRequests, ErrorResponse("服务繁忙,请稍后再试"))
                AdminSessionModule.LoginOutcome.InvalidCredentials ->
                    call.respond(HttpStatusCode.Unauthorized, ErrorResponse("密码错误"))
            }
        }

        post("/api/web/logout") {
            call.response.headers.append(
                "Set-Cookie",
                adminSession.clearCookieHeader(call.request.local.scheme == "https"),
            )
            call.respond(OkResponse(true))
        }

        post("/api/web/setup") {
            val body = runCatching { call.receive<SetupRequest>() }.getOrNull()
            if (body == null || !adminSession.setupPassword(body.setupToken, body.username, body.password)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("setup token 无效或密码过短"))
                return@post
            }
            call.respond(OkResponse(true))
        }

        get("/api/web/status") {
            val status = adminSession.status(
                call.request.header("Authorization"),
                call.request.cookies["wcs_session"],
            )
            call.respond(StatusResponse(passwordSet = status.passwordSet, authenticated = status.authenticated))
        }

                // ---- 同步 API(Bearer 保护):手动拦截,行为直白 ----
        route("/api/sync") {
            intercept(ApplicationCallPipeline.Call) {
                val token = context.request.headers["Authorization"]?.removePrefix("Bearer ")?.trim()
                val tokenOk = token != null && java.security.MessageDigest.isEqual(
                    token.toByteArray(Charsets.UTF_8),
                    config.syncToken.toByteArray(Charsets.UTF_8),
                )
                if (!tokenOk) {
                    context.respond(HttpStatusCode.Unauthorized, ErrorResponse("未授权"))
                    finish()
                }
            }
            syncRoutes(auth, config, layout, replicaStore, fileLanding)
        }
        clientRoutes(config.syncToken, controlStore, layout.dataDir.resolve("deploy"))
        webRoutes(adminSession, config, layout, controlStore, replicaStore)


        // ---- 网页前端(微信原生样式 SPA)----
        staticResources("/static", "static")
        get("/") {
            val html = javaClass.getResource("/static/index.html")?.readText()
                ?: run {
                    call.respond(HttpStatusCode.NotFound, ErrorResponse("index not found"))
                    return@get
                }
            call.respondText(html, io.ktor.http.ContentType.Text.Html)
        }
    }
}

@Serializable
data class LoginRequest(val username: String = "admin", val password: String, val remember: Boolean = false)

@Serializable
data class SetupRequest(val setupToken: String, val username: String = "admin", val password: String)

@Serializable
data class StatusResponse(val passwordSet: Boolean, val authenticated: Boolean = false)

@Serializable
data class OkResponse(val ok: Boolean)

