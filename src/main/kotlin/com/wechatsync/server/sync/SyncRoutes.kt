package com.wechatsync.server.sync

import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Routing

/**
 * 同步 API 路由族(POST /api/sync/...),Bearer 认证。
 * 端点契约与客户端 WeChatSync 对齐:
 * - POST /api/sync/files            文件原样镜像(octet-stream + X-* 头 + sha256 校验)
 * - POST /api/sync/database-changes 数据库行级变更(JSON,schema+rows+watermarks)
 * - POST /api/sync/keys             密钥版本化上传(明文文本)
 */
fun Routing.syncRoutes(
    auth: AdminAuth,
    config: ServerConfig,
    layout: StorageLayout,
) {
    fileSyncRoutes(config, layout)
    databaseSyncRoutes(config, layout)
    keySyncRoutes(config, layout)
}
