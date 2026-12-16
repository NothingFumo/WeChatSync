package com.wechatsync.server.sync

import com.wechatsync.server.api.DatabaseChangeResponse
import com.wechatsync.server.api.DatabaseIndexErrorDto
import com.wechatsync.server.api.ErrorResponse
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.db.SyncedRow
import com.wechatsync.server.storage.StorageLayout
import io.ktor.http.HttpStatusCode
import io.ktor.server.request.header
import io.ktor.server.request.receive
import io.ktor.server.response.respond
import io.ktor.server.routing.Route
import io.ktor.server.routing.post
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import org.slf4j.LoggerFactory

/**
 * POST /api/sync/database-changes:数据库行级变更同步。
 *
 * 请求体 JSON(与客户端 DatabaseSyncItem/DatabaseSyncedRow 契约对齐):
 * - databaseRelativePath:微信库相对路径(如 db_storage/message/message_0.db)
 * - schema:DDL 列表(首同步携带,服务端幂等执行)
 * - rows:[{tableName, rowId, values}] 按 (表,rowid) 增量 upsert
 * - watermarks:[{tableName, rowId}] 水位回执(幂等推进)
 * - hasMoreRows / changeKind / rowReadStatus / rowReadError:读取状态(记录于日志)
 *
 * 落盘:data/accounts/<wxid>/db/<path>.sqlite(SQLCipher 加密重建库,dbKey 加密,无明文副本)。
 * 响应:{"applied": 实际写入行数, "watermarks": 接收水位数}
 */
fun Route.databaseSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
    replicaStore: ReplicaStore,
) {
    val log = LoggerFactory.getLogger("DatabaseSyncRoutes")

    post("/database-changes") {
        val account = call.request.header("X-Account")?.trim().orEmpty()
        if (account.isEmpty()) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("缺少 X-Account"))
            return@post
        }
        if (!com.wechatsync.server.storage.StorageLayout.isValidAccount(account)) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法账号标识"))
            return@post
        }
        val body = runCatching { call.receive<DatabaseChangesRequest>() }.getOrElse {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("请求体解析失败"))
            return@post
        }
        val dbPath = layout.resolveDbTarget(account, body.databaseRelativePath)
        if (dbPath == null) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("非法 databaseRelativePath"))
            return@post
        }
        if (body.rows.size > MAX_ROWS_PER_BATCH) {
            call.respond(HttpStatusCode.BadRequest, ErrorResponse("单批行数超过上限"))
            return@post
        }

        val report = replicaStore.applyBatchReport(
            account,
            body.databaseRelativePath,
            body.schema,
            body.rows.map { SyncedRow(it.tableName, it.rowId, it.values.toJdbcMap()) },
        ) ?: run {
            call.respond(HttpStatusCode.ServiceUnavailable, ErrorResponse("账号缺少 dbKey，数据库暂不同步"))
            return@post
        }

        if (!body.hasMoreRows && (body.rowReadStatus == "error")) {
            log.warn(
                "数据库行读取异常 account={} db={} status={} error={}",
                account, body.databaseRelativePath, body.rowReadStatus, body.rowReadError,
            )
        }
        log.info(
            "数据库变更落库 account={} db={} rows={} applied={} watermarks={} hasMore={} indexErrors={}",
            account, body.databaseRelativePath, body.rows.size, report.applied, body.watermarks.size, body.hasMoreRows,
            report.indexErrors.size,
        )
        if (report.indexErrors.isNotEmpty()) {
            log.warn(
                "数据库派生索引失败 account={} db={} failures={}",
                account, body.databaseRelativePath, report.indexErrors.joinToString("; ") { "${it.table}#${it.rowId}: ${it.message}" },
            )
        }
        call.respond(
            DatabaseChangeResponse(
                applied = report.applied,
                watermarks = body.watermarks.size,
                indexErrors = report.indexErrors.map { DatabaseIndexErrorDto(it.table, it.rowId, it.message) },
            )
        )
    }
}

@Serializable
data class DatabaseChangesRequest(
    val databaseRelativePath: String = "",
    val changeKind: String? = null,
    val schema: List<String> = emptyList(),
    val rows: List<SyncedRowDto> = emptyList(),
    val watermarks: List<RowWatermarkDto> = emptyList(),
    val hasMoreRows: Boolean = false,
    val rowReadStatus: String? = null,
    val rowReadError: String? = null,
)

@Serializable
data class SyncedRowDto(
    val tableName: String = "",
    val rowId: Long = 0,
    val values: Map<String, JsonElement> = emptyMap(),
)

@Serializable
data class RowWatermarkDto(
    val tableName: String = "",
    val rowId: Long = 0,
)

/** 协议 v2 的带类型值：{t:"n|i|r|s|b", v:...} */
private fun decodeTyped(obj: JsonObject): Any? {
    val type = obj["t"]?.let { runCatching { it.jsonPrimitive.content }.getOrNull() }
    val value = obj["v"]
    return when (type) {
        "n" -> null
        "i" -> value?.let { runCatching { it.jsonPrimitive.longOrNull }.getOrNull() }
        "r" -> value?.let { runCatching { it.jsonPrimitive.doubleOrNull }.getOrNull() }
        "s" -> value?.let { runCatching { it.jsonPrimitive.contentOrNull }.getOrNull() }
        "b" -> value?.let {
            runCatching { java.util.Base64.getDecoder().decode(it.jsonPrimitive.content) }.getOrNull()
        }
        else -> obj.toString()
    }
}

/** JsonElement → JDBC 值:协议 v2 带类型对象优先,兼容原始标量;数组与对象压成 JSON 文本 */
fun Map<String, JsonElement>.toJdbcMap(): Map<String, Any?> = mapValues { (_, v) ->
    if (v is JsonObject) {
        return@mapValues decodeTyped(v)
    }
    when (v) {
        is JsonNull -> null
        is JsonPrimitive -> when {
            v.isString -> v.contentOrNull
            v.booleanOrNull != null -> v.booleanOrNull
            v.longOrNull != null -> v.longOrNull
            v.doubleOrNull != null -> v.doubleOrNull
            else -> v.content
        }
        else -> v.toString()
    }
}

/** 单批行数上限(防 JSON 全量驻留内存放大) */
private const val MAX_ROWS_PER_BATCH = 100_000
