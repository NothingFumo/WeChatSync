package com.wechatsync.server.web

import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.config.ServerConfig
import com.wechatsync.server.storage.StorageLayout
import io.ktor.server.routing.Routing

/**
 * 网页数据 API(/api/web/...),会话 token 认证:
 * - GET  /api/web/accounts            账号(wxid)列表
 * - GET  /api/web/<wxid>/sessions     会话列表
 * - GET  /api/web/<wxid>/messages     消息分页
 * - GET  /api/web/<wxid>/moments      朋友圈
 * - GET  /api/web/<wxid>/contacts     联系人
 * - GET  /api/web/<wxid>/media/...    媒体解密(图片/视频)
 * 前端静态资源由静态文件插件托管(微信原生样式)。
 */
fun Routing.webRoutes(
    auth: AdminAuth,
    config: ServerConfig,
    layout: StorageLayout,
) {
    // 实现见后续提交
}
