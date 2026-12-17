package com.wechatsync.server.sync

import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Route

/**
 * 同步 API 路由族,挂载于 /api/sync 之下(外层 route 已提供 Bearer 拦截):
 * - POST /api/sync/files            文件原样镜像(octet-stream + X-* 头 + sha256 校验)
 * - POST /api/sync/database-changes 数据库行级变更(JSON,schema+rows+watermarks)
 * - POST /api/sync/files keys/ 前缀  密钥版本化上传(转存密钥专区)
 */
fun Route.syncRoutes(
    auth: AdminAuth,
    config: ServerConfig,
    layout: StorageLayout,
    replicaStore: com.wechatsync.server.db.ReplicaStore,
    fileLanding: FileLandingModule,
) {
    fileSyncRoutes(layout, fileLanding)
    batchSyncRoutes(layout, fileLanding)
    databaseSyncRoutes(config, layout, replicaStore)
    keySyncRoutes(config, layout)
}

