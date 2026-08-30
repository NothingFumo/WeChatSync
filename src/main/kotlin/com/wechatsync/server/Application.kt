package com.wechatsync.server

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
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
    log.info("同步 API Bearer token: ${config.syncToken}")
    embeddedServer(Netty, port = config.port, host = config.host, module = { module(config) }).start(wait = true)
}

fun Application.module(config: ServerConfig = ServerConfig.load()) {
    val log = LoggerFactory.getLogger("WeChatSyncServer")
    val auth = AdminAuth(config)
    val layout = StorageLayout(config.dataDir)

    install(CallLogging)
    install(ContentNegotiation) {
        json(Json { ignoreUnknownKeys = true })
    }
    install(StatusPages) {
        exception<Throwable> { call, cause ->
            log.error("请求处理异常: ${call.request.local.uri}", cause)
            call.respond(HttpStatusCode.InternalServerError, ErrorResponse(cause.message ?: "internal error"))
        }
    }

    routing {
        get("/api/health") {
            call.respondText("ok")
        }

        // ---- 网页端认证 ----
        post("/api/web/login") {
            val body = runCatching { call.receive<LoginRequest>() }.getOrNull()
            if (body == null || !auth.verifyPassword(body.password)) {
                call.respond(HttpStatusCode.Unauthorized, ErrorResponse("密码错误"))
                return@post
            }
            call.respond(LoginResponse(auth.createSession()))
        }

        post("/api/web/logout") {
            call.request.header("Authorization")?.removePrefix("Bearer ")?.let { auth.revokeSession(it) }
            call.respond(OkResponse(true))
        }

        post("/api/web/setup") {
            val body = runCatching { call.receive<SetupRequest>() }.getOrNull()
            if (body == null || !auth.setupPassword(body.setupToken, body.password)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("setup token 无效或密码过短"))
                return@post
            }
            call.respond(OkResponse(true))
        }

        get("/api/web/status") {
            call.respond(StatusResponse(passwordSet = auth.isPasswordSet))
        }

                // ---- 同步 API(Bearer 保护):手动拦截,行为直白 ----
        route("/api/sync") {
            intercept(ApplicationCallPipeline.Call) {
                val token = context.request.headers["Authorization"]?.removePrefix("Bearer ")?.trim()
                if (token != config.syncToken) {
                    context.respond(HttpStatusCode.Unauthorized, ErrorResponse("未授权"))
                    finish()
                }
            }
            syncRoutes(auth, config, layout)
        }
        webRoutes(auth, config, layout)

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
data class LoginRequest(val password: String)

@Serializable
data class SetupRequest(val setupToken: String, val password: String)

@Serializable
data class StatusResponse(val passwordSet: Boolean)

@Serializable
data class LoginResponse(val token: String)

@Serializable
data class OkResponse(val ok: Boolean)
