package com.wechatsync.server.api

/**
 * 客户端控制面 module：指令语义、在线判定、离线挂起、部署 token 全部收在这里。
 * 路由层只负责 HTTP 映射与基址解析。
 */
class ClientControlModule(
    private val store: ClientControlStore = ClientControlStore(),
    private val deployTokens: DeployTokenStore = DeployTokenStore(),
) {
    data class CommandResult(val deferred: Boolean)

    fun commands(machineId: String): List<ClientCommand> = store.drain(machineId)

    fun heartbeat(heartbeat: ClientHeartbeat) = store.recordHeartbeat(heartbeat)

    fun clients(): List<ClientHeartbeat> = store.clients()

    /**
     * redeploy：在线（心跳窗口内）入队并附带一次性安装 URL；离线则挂起 pendingDeploy。
     * 其他指令直接入队。
     */
    fun command(
        machineId: String,
        command: ClientCommand,
        baseUrl: String,
        now: Long = System.currentTimeMillis(),
    ): CommandResult {
        if (!command.name.equals("redeploy", ignoreCase = true)) {
            store.enqueue(machineId, command)
            return CommandResult(deferred = false)
        }
        val heartbeat = store.heartbeat(machineId)
        val online = heartbeat != null && now - heartbeat.receivedAt < ONLINE_WINDOW_MS
        if (!online) {
            store.setPendingDeploy(machineId, PENDING_TTL_MS)
            return CommandResult(deferred = true)
        }
        val url = if (command.url.isNullOrBlank()) installUrl(baseUrl) else command.url
        store.enqueue(machineId, ClientCommand(command.name, url))
        return CommandResult(deferred = false)
    }

    /** 引导任务拉取：有挂起则返回一次性安装脚本 URL，否则 null。 */
    fun bootstrap(machineId: String, baseUrl: String): String? =
        if (store.takePendingDeploy(machineId)) installUrl(baseUrl) else null

    /** 网页生成安装命令。 */
    fun issueDeployCommand(baseUrl: String): DeployCommandResponse {
        val (token, expiresAt) = deployTokens.issue()
        val command = "powershell -NoProfile -ExecutionPolicy Bypass -Command " +
            "\"iwr '$baseUrl/api/deploy/install.ps1?t=$token' -UseBasicParsing | iex\""
        return DeployCommandResponse(command = command, expiresAt = expiresAt)
    }

    fun consumeDeployToken(token: String?): Boolean = deployTokens.consume(token)

    fun isValidMachineId(machineId: String): Boolean = MACHINE_ID.matches(machineId)

    private fun installUrl(baseUrl: String): String =
        "$baseUrl/api/deploy/install.ps1?t=${deployTokens.issue().first}"

    companion object {
        private val MACHINE_ID = Regex("^[0-9a-f]{32}$")
        private const val ONLINE_WINDOW_MS = 120_000L
        private const val PENDING_TTL_MS = 24 * 60 * 60_000L
    }
}
