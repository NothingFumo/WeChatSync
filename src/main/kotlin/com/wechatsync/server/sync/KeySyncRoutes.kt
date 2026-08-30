package com.wechatsync.server.sync

import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.HttpStatusCode
import io.ktor.server.request.header
import io.ktor.server.request.receiveText
import io.ktor.server.response.respond
import io.ktor.server.routing.Route
import io.ktor.server.routing.post
import kotlinx.serialization.Serializable
import org.slf4j.LoggerFactory
import java.time.Instant
import kotlin.io.path.createDirectories
import kotlin.io.path.writeText

/**
 * POST /api/sync/keys:密钥版本化上传。
 *
 * 请求体为密钥文本(与 read_weixin_key 输出同构,每行 "字段:值":
 * dbKey:/imageXorKey:/imageAesKey:/dataPath:),X-Account 指定账号。
 * 落盘 data/accounts/<wxid>/keys/<UTC毫秒时间戳>.txt,**追加不覆盖**,
 * 每个版本独立文件,天然保留历史。响应 201 返回文件名。
 */
fun Route.keySyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    val log = LoggerFactory.getLogger("KeySyncRoutes")

    post("/keys") {
        val account = call.request.header("X-Account")?.trim().orEmpty()
        if (account.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 X-Account"))
            return@post
        }
        val text = call.receiveText().trim()
        if (text.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("密钥内容为空"))
            return@post
        }

        val keysDir = layout.keysDir(account)
        keysDir.createDirectories()
        val fileName = "${Instant.now().toEpochMilli()}.txt"
        keysDir.resolve(fileName).writeText(text)
        log.info("密钥版本落盘 account={} file={} 内容摘要={}", account, fileName, summarize(text))
        call.respond(KeyUploadResponse(fileName))
    }
}

@Serializable
data class KeyUploadResponse(val file: String)

/** 日志脱敏:只打印键名与 dbKey 前 8 位 */
private fun summarize(text: String): String {
    val lines = text.lines().filter { it.contains(":") }
    return lines.joinToString(";") { line ->
        val (k, v) = line.split(":", limit = 2)
        val masked = if (k.trim() == "dbKey") v.take(8) + "…" else "<len=${v.trim().length}>"
        "${k.trim()}:$masked"
    }
}
