package com.wechatsync.server.api

import io.ktor.http.HttpStatusCode
import io.ktor.server.application.ApplicationCallPipeline
import io.ktor.server.request.header
import io.ktor.server.request.receive
import io.ktor.server.response.respond
import io.ktor.server.response.respondFile
import io.ktor.server.response.respondText
import io.ktor.server.request.host
import io.ktor.server.request.port
import io.ktor.server.routing.Route
import io.ktor.server.routing.get
import io.ktor.server.routing.intercept
import io.ktor.server.routing.post
import io.ktor.server.routing.route
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicInteger
import com.wechatsync.server.OkResponse

@Serializable
data class ClientCommand(
    val name: String,
    val url: String? = null,
)

@Serializable
data class CommandsResponse(
    val commands: List<ClientCommand> = emptyList(),
    val intervalSeconds: Int = 60,
)

@Serializable
data class ClientHeartbeat(
    val machineId: String = "",
    val version: String = "",
    val paused: Boolean = false,
    val pending: Int = 0,
    val fatal: String? = null,
    val at: String = "",
    val receivedAt: Long = 0L,
)

@Serializable
data class BootstrapResponse(val url: String)

@Serializable
data class DeployCommandResponse(
    val command: String,
    val expiresAt: Long,
)

/** 控制面内存态:指令队列 + 最新心跳。重启即清空(客户端 60s 内会重连)。 */
class ClientControlStore {
    private val commands = ConcurrentHashMap<String, ConcurrentLinkedQueue<ClientCommand>>()
    private val heartbeats = ConcurrentHashMap<String, ClientHeartbeat>()
    private val pendingDeploy = ConcurrentHashMap<String, Long>()

    fun enqueue(machineId: String, command: ClientCommand) {
        commands.computeIfAbsent(machineId) { ConcurrentLinkedQueue() }.add(command)
    }

    fun drain(machineId: String): List<ClientCommand> {
        val queue = commands[machineId] ?: return emptyList()
        val result = ArrayList<ClientCommand>()
        while (true) {
            val item = queue.poll() ?: break
            result.add(item)
        }
        return result
    }

    fun recordHeartbeat(heartbeat: ClientHeartbeat) {
        if (heartbeat.machineId.isEmpty()) return
        heartbeats[heartbeat.machineId] = heartbeat.copy(receivedAt = System.currentTimeMillis())
        // 主程序已恢复在线：清掉离线部署挂起标记
        pendingDeploy.remove(heartbeat.machineId)
    }

    fun setPendingDeploy(machineId: String, ttlMillis: Long = 24 * 60 * 60_000L) {
        pendingDeploy[machineId] = System.currentTimeMillis() + ttlMillis
    }

    fun takePendingDeploy(machineId: String): Boolean {
        val expiresAt = pendingDeploy[machineId] ?: return false
        if (expiresAt < System.currentTimeMillis()) {
            pendingDeploy.remove(machineId)
            return false
        }
        return true
    }

    fun heartbeat(machineId: String): ClientHeartbeat? = heartbeats[machineId]

    fun clients(): List<ClientHeartbeat> = heartbeats.values.sortedByDescending { it.receivedAt }

    companion object {
        val MACHINE_ID = Regex("^[0-9a-f]{32}$")
    }
}

/** 一次性部署 token:限时 + 限次,内存态。 */
class DeployTokenStore {
    private data class Entry(val expiresAt: Long, val remaining: AtomicInteger)

    private val tokens = ConcurrentHashMap<String, Entry>()

    fun issue(ttlMillis: Long = 10 * 60_000L, uses: Int = 5): Pair<String, Long> {
        val token = java.util.UUID.randomUUID().toString().replace("-", "")
        val expiresAt = System.currentTimeMillis() + ttlMillis
        tokens[token] = Entry(expiresAt, AtomicInteger(uses))
        return token to expiresAt
    }

    fun consume(token: String?): Boolean {
        if (token.isNullOrEmpty()) return false
        val entry = tokens[token] ?: return false
        if (entry.expiresAt < System.currentTimeMillis()) {
            tokens.remove(token)
            return false
        }
        if (entry.remaining.decrementAndGet() < 0) {
            tokens.remove(token)
            return false
        }
        return true
    }
}

/**
 * 客户端控制面与部署端点。
 * /api/client/...  :Bearer(sync token)保护,客户端每 60s 轮询。
 * /api/deploy/...  :一次性 token(curl/浏览器直接下载)。
 */
fun Route.clientRoutes(
    syncToken: String,
    controlStore: ClientControlStore,
    deployTokenStore: DeployTokenStore,
    deployDir: java.nio.file.Path,
) {
    route("/api/client") {
        intercept(ApplicationCallPipeline.Call) {
            val token = context.request.headers["Authorization"]?.removePrefix("Bearer ")?.trim()
            val ok = token != null && MessageDigest.isEqual(
                token.toByteArray(Charsets.UTF_8),
                syncToken.toByteArray(Charsets.UTF_8),
            )
            if (!ok) {
                context.respond(HttpStatusCode.Unauthorized, ErrorResponse("未授权"))
                finish()
            }
        }
        get("/commands") {
            val machineId = call.request.queryParameters["machineId"] ?: ""
            if (!ClientControlStore.MACHINE_ID.matches(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@get
            }
            call.respond(CommandsResponse(commands = controlStore.drain(machineId)))
        }
        get("/bootstrap") {
            val machineId = call.request.queryParameters["machineId"] ?: ""
            if (!ClientControlStore.MACHINE_ID.matches(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@get
            }
            if (!controlStore.takePendingDeploy(machineId)) {
                call.respond(HttpStatusCode.NoContent)
                return@get
            }
            val (token, _) = deployTokenStore.issue()
            call.respond(BootstrapResponse(call.baseUrl() + "/api/deploy/install.ps1?t=" + token))
        }
        post("/heartbeat") {
            val body = runCatching { call.receive<ClientHeartbeat>() }.getOrNull()
            if (body == null || !ClientControlStore.MACHINE_ID.matches(body.machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法心跳"))
                return@post
            }
            controlStore.recordHeartbeat(body)
            call.respond(OkResponse(true))
        }
    }

    route("/api/deploy") {
        get("/install.ps1") {
            val token = call.request.queryParameters["t"]
            if (!deployTokenStore.consume(token)) {
                call.respond(HttpStatusCode.Unauthorized, ErrorResponse("部署 token 无效或已过期"))
                return@get
            }
            call.respondText(
                buildInstallScript(call.baseUrl(), token!!),
                io.ktor.http.ContentType.Text.Plain,
            )
        }
        get("/client.zip") {
            val token = call.request.queryParameters["t"]
            if (!deployTokenStore.consume(token)) {
                call.respond(HttpStatusCode.Unauthorized, ErrorResponse("部署 token 无效或已过期"))
                return@get
            }
            val file = deployDir.resolve("client.zip")
            if (!java.nio.file.Files.isRegularFile(file)) {
                call.respond(HttpStatusCode.NotFound, ErrorResponse("部署包未上传"))
                return@get
            }
            call.respondFile(file.toFile())
        }
    }
}

private fun buildInstallScript(baseUrl: String, token: String): String {
    val nl = "\n"
    return buildString {
        append("\$ErrorActionPreference = 'SilentlyContinue'").append(nl)
        append("\$base = '").append(baseUrl).append("'").append(nl)
        append("\$token = '").append(token).append("'").append(nl)
        append("\$zip = Join-Path \$env:TEMP (\"wcs-\" + [guid]::NewGuid().ToString('N') + \".zip\")").append(nl)
        append("\$dir = Join-Path \$env:LOCALAPPDATA 'WeChatSync'").append(nl)
        append("Invoke-WebRequest -UseBasicParsing -Uri \"\$base/api/deploy/client.zip?t=\$token\" -OutFile \$zip").append(nl)
        append("New-Item -ItemType Directory -Force -Path \$dir | Out-Null").append(nl)
        append("Expand-Archive -Path \$zip -DestinationPath \$dir -Force").append(nl)
        append("Start-Process -FilePath (Join-Path \$dir 'WcsSyncHost.exe')").append(nl)
        append("Remove-Item -Force \$zip").append(nl)
    }
}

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
