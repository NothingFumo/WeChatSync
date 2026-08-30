package com.wechatsync.server

import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import kotlin.test.Test
import kotlin.test.assertEquals
import java.nio.file.Files

class AuthTest {

    private fun testConfig(): com.wechatsync.server.config.ServerConfig {
        val tmp = Files.createTempDirectory("wcss-test")
        return com.wechatsync.server.config.ServerConfig.load(
            mapOf(
                "WECHATSYNC_DATA_DIR" to tmp.toString(),
                "WECHATSYNC_SERVER_TOKEN" to "test-token-123",
            )
        )
    }

    @Test
    fun syncApiRejectsMissingToken() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("X-Account", "wxid_test")
            header("X-Path", "a.txt")
            contentType(ContentType.Application.OctetStream)
            setBody("hello")
        }
        assertEquals(HttpStatusCode.Unauthorized, resp.status)
    }

    @Test
    fun syncApiRejectsWrongToken() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer wrong-token")
            header("X-Account", "wxid_test")
            header("X-Path", "a.txt")
            contentType(ContentType.Application.OctetStream)
            setBody("hello")
        }
        assertEquals(HttpStatusCode.Unauthorized, resp.status)
    }

    @Test
    fun syncApiAcceptsValidToken() = testApplication {
        val cfg = testConfig()
        application { module(cfg) }
        val resp = client.post("/api/sync/files") {
            header("Authorization", "Bearer test-token-123")
            header("X-Account", "wxid_test")
            header("X-Path", "a.txt")
            contentType(ContentType.Application.OctetStream)
            setBody("hello")
        }
        assertEquals(HttpStatusCode.Created, resp.status)
    }
}
