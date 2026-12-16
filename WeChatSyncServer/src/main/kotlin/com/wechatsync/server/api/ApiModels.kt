package com.wechatsync.server.api

import kotlinx.serialization.Serializable

/** 通用错误响应 */
@Serializable
data class ErrorResponse(val error: String)

/** 文件镜像上传成功响应 */
@Serializable
data class FileUploadResponse(val path: String, val size: Long, val sha256: String)

/** 数据库变更接收响应：FTS 派生索引失败不阻塞主数据，但必须显式返回。 */
@Serializable
data class DatabaseIndexErrorDto(
    val table: String,
    val rowId: Long,
    val message: String,
)

@Serializable
data class DatabaseChangeResponse(
    val applied: Int,
    val watermarks: Int,
    val indexErrors: List<DatabaseIndexErrorDto>,
)
