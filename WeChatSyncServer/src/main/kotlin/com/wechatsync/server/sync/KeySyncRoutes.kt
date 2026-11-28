package com.wechatsync.server.sync

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Route

/**
 * 密钥同步已收敛:单一入口为 POST /api/sync/files 的 keys/<wxid>/<时间戳>.txt 路径
 * (服务器转存密钥专区,见 FileSyncRoutes)。独立端点 /api/sync/keys 已移除。
 * 此文件保留占位,避免 SyncRoutes 引用缺失;端点删除决策见 ADR-0004。
 */
fun Route.keySyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    // 密钥经 files 端点 keys/ 前缀上传,无独立端点
}
