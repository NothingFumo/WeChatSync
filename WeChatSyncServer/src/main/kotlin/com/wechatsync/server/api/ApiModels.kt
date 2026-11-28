package com.wechatsync.server.api

import kotlinx.serialization.Serializable

/** 通用错误响应 */
@Serializable
data class ErrorResponse(val error: String)

/** 文件镜像上传成功响应 */
@Serializable
data class FileUploadResponse(val path: String, val size: Long, val sha256: String)

/** 数据库变更接收响应 */
@Serializable
data class DatabaseChangeResponse(val applied: Int, val watermarks: Int)
