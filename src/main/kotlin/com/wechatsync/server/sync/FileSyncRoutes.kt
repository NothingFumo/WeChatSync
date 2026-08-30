package com.wechatsync.server.sync

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Routing

/**
 * POST /api/sync/files:文件原样镜像上传。
 * 请求体为文件字节流(octet-stream),元数据经 X-* 头传递:
 * - X-Account:wxid(账号目录)
 * - X-Path:相对路径(相对 xwechat_files/<wxid>,正斜杠)
 * - X-Content-Type / X-Sha256 / X-Mtime:内容类型、SHA-256(服务端校验)、最后修改时间(UTC ISO8601)
 * 落盘:data/accounts/<wxid>/mirror/<relpath>,sha256 不符返回 400。
 */
fun Routing.fileSyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    // 实现见后续提交
}
