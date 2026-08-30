package com.wechatsync.server

import io.ktor.server.application.Application
import io.ktor.server.engine.embeddedServer
import io.ktor.server.netty.Netty
import io.ktor.server.response.respondText
import io.ktor.server.routing.get
import io.ktor.server.routing.routing
import org.slf4j.LoggerFactory

fun main() {
    embeddedServer(Netty, port = 5032, host = "0.0.0.0", module = Application::module).start(wait = true)
}

fun Application.module() {
    val log = LoggerFactory.getLogger("WeChatSyncServer")
    log.info("WeChatSyncServer 启动")

    routing {
        get("/api/health") {
            call.respondText("ok")
        }
    }
}
