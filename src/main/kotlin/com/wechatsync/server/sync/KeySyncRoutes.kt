package com.wechatsync.server.sync

import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Routing

/**
 * POST /api/sync/keys:密钥版本化上传。
 * 请求体为密钥文本(与 read_weixin_key 输出同构:dbKey:/imageXorKey:/imageAesKey:/dataPath:),
 * X-Account 指定账号。落盘 data/accounts/<wxid>/keys/<UTC毫秒时间戳>.txt,追加不覆盖。
 */
fun Routing.keySyncRoutes(
    config: ServerConfig,
    layout: StorageLayout,
) {
    // 实现见后续提交
}
