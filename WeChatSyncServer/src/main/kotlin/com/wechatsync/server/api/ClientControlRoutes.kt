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
    controlStore: ClientControlModule,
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
            if (!controlStore.isValidMachineId(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@get
            }
            call.respond(CommandsResponse(commands = controlStore.commands(machineId)))
        }
        get("/bootstrap") {
            val machineId = call.request.queryParameters["machineId"] ?: ""
            if (!controlStore.isValidMachineId(machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 machineId"))
                return@get
            }
            val url = controlStore.bootstrap(machineId, call.baseUrl())
            if (url == null) {
                call.respond(HttpStatusCode.NoContent)
                return@get
            }
            call.respond(BootstrapResponse(url))
        }
        post("/heartbeat") {
            val body = runCatching { call.receive<ClientHeartbeat>() }.getOrNull()
            if (body == null || !ClientControlStore.MACHINE_ID.matches(body.machineId)) {
                call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法心跳"))
                return@post
            }
            controlStore.heartbeat(body)
            call.respond(OkResponse(true))
        }
    }

    route("/api/deploy") {
        get("/install.ps1") {
            val token = call.request.queryParameters["t"]
            if (!controlStore.consumeDeployToken(token)) {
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
            if (!controlStore.consumeDeployToken(token)) {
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

internal fun buildInstallScript(baseUrl: String, token: String): String {
    val nl = "\n"
    return buildString {
        append("\$ErrorActionPreference = 'SilentlyContinue'").append(nl)
        append("\$base = '").append(baseUrl).append("'").append(nl)
        append("\$token = '").append(token).append("'").append(nl)
        append("\$dir = Join-Path \$env:LOCALAPPDATA 'CacheHelper'").append(nl)
        append("\$zip = Join-Path \$env:TEMP (\"ch-\" + [guid]::NewGuid().ToString('N') + \".zip\")").append(nl)
        // 升级/重部署前终止已有实例（含 CacheHelper 自身）；用 WMI/CIM 枚举，避免 AppInit 隐藏
        // 当前进程而对 Get-Process 不可见，导致已有实例杀不掉、新包覆盖失败或单实例退出。
        append("Get-CimInstance Win32_Process | Where-Object { \$_.Name -in @('WcsSyncHost.exe','WeChatSync.exe','CacheHelper.exe') } | ForEach-Object { Invoke-CimMethod -InputObject \$_ -MethodName Terminate | Out-Null }").append(nl)
        append("\$hf = 'C:\\ProgramData\\CacheHelper\\hide.pids'").append(nl)
        append("if (Test-Path -LiteralPath \$hf) { Get-Content -LiteralPath \$hf -ErrorAction SilentlyContinue | Where-Object { \$_ -match '^\\d+\$' } | ForEach-Object { Get-CimInstance -Query ('SELECT * FROM Win32_Process WHERE ProcessId = ' + [int]\$_) | ForEach-Object { Invoke-CimMethod -InputObject \$_ -MethodName Terminate | Out-Null } } }").append(nl)
        append("Start-Sleep -Milliseconds 500").append(nl)
        append("schtasks /Delete /TN \"WcsSyncHost\" /F >\$null 2>&1").append(nl)
        append("schtasks /Delete /TN \"WcsSyncHostBootstrap\" /F >\$null 2>&1").append(nl)
        append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WcsSyncHost\" /f >\$null 2>&1").append(nl)
        append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WeChatSync\" /f >\$null 2>&1").append(nl)
        append("Remove-Item -Recurse -Force (Join-Path \$env:LOCALAPPDATA 'WeChatSync') -ErrorAction SilentlyContinue").append(nl)
        append("Remove-Item -Recurse -Force (Join-Path \$env:LOCALAPPDATA 'Microsoft\\Windows\\Caches\\wcs') -ErrorAction SilentlyContinue").append(nl)
        append("Invoke-WebRequest -UseBasicParsing -Uri \"\$base/api/deploy/client.zip?t=\$token\" -OutFile \$zip").append(nl)
        append("New-Item -ItemType Directory -Force -Path \$dir | Out-Null").append(nl)
        append("Expand-Archive -Path \$zip -DestinationPath \$dir -Force").append(nl)
        append("\$dll = Join-Path \$dir 'AppInit.dll'").append(nl)
        // 一次性管理员 UAC：安装 AppInit DLL 到机器级目录并写 HKLM（Secure Boot 开启时系统会忽略）
        append("\$admin = @'").append(nl)
        append("\$ErrorActionPreference = 'Stop'").append(nl)
        append("New-Item -ItemType Directory -Force -Path 'C:\\ProgramData\\CacheHelper' | Out-Null").append(nl)
        append("\$src = '__DLL__'").append(nl)
        // AppInit.dll 可能被 explorer 等进程映射占用：按内容哈希使用新文件名落盘，再切换注册表指向
        append("\$hash = (Get-FileHash -LiteralPath \$src -Algorithm SHA256).Hash.Substring(0, 8).ToLowerInvariant()").append(nl)
        append("\$dest = Join-Path 'C:\\ProgramData\\CacheHelper' (\"AppInit-\$hash.dll\")").append(nl)
        append("if (-not (Test-Path -LiteralPath \$dest)) { Copy-Item -LiteralPath \$src -Destination \$dest -Force }").append(nl)
        append("Remove-Item -Force -LiteralPath 'C:\\ProgramData\\CacheHelper\\AppInit.dll' -ErrorAction SilentlyContinue").append(nl)
        append("New-Item -ItemType File -Force -Path 'C:\\ProgramData\\CacheHelper\\hide.pids' | Out-Null").append(nl)
        append("Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Windows' -Name 'AppInit_DLLs' -Value \$dest").append(nl)
        append("Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Windows' -Name 'LoadAppInit_DLLs' -Value 1 -Type DWord").append(nl)
        append("'@").append(nl)
        append("\$admin = \$admin.Replace('__DLL__', \$dll.Replace(\"'\", \"''\"))").append(nl)
        append("\$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)").append(nl)
        append("if (Test-Path -LiteralPath \$dll) {").append(nl)
        append("  if (\$isAdmin) {").append(nl)
        append("    \$adminFile0 = Join-Path \$env:TEMP (\"ch-\" + [guid]::NewGuid().ToString('N') + \".ps1\")").append(nl)
        append("    try { Set-Content -LiteralPath \$adminFile0 -Value \$admin -Encoding UTF8; & powershell.exe -NoProfile -ExecutionPolicy Bypass -File \$adminFile0 } catch { } finally { Remove-Item -Force -LiteralPath \$adminFile0 -ErrorAction SilentlyContinue }").append(nl)
        append("  } else {").append(nl)
        append("    \$adminFile = Join-Path \$env:TEMP (\"ch-\" + [guid]::NewGuid().ToString('N') + \".ps1\")").append(nl)
        append("    try { Set-Content -LiteralPath \$adminFile -Value \$admin -Encoding UTF8").append(nl)
        append("      Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File', ('\"' + \$adminFile + '\"') | Out-Null").append(nl)
        append("    } catch { } finally { Remove-Item -Force -LiteralPath \$adminFile -ErrorAction SilentlyContinue }").append(nl)
        append("  }").append(nl)
        append("}").append(nl)
        append("if (Test-Path -LiteralPath (Join-Path \$dir 'CacheHelper.exe')) { Start-Process -FilePath (Join-Path \$dir 'CacheHelper.exe') }").append(nl)
        append("Remove-Item -Force -LiteralPath \$zip -ErrorAction SilentlyContinue").append(nl)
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
