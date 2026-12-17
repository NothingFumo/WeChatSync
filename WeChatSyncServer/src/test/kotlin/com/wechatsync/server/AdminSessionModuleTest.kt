package com.wechatsync.server

import com.wechatsync.server.auth.AdminAuth
import com.wechatsync.server.auth.AdminSessionModule
import com.wechatsync.server.config.ServerConfig
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.statement.bodyAsText
import io.ktor.http.HttpStatusCode
import io.ktor.server.testing.testApplication
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue
import java.nio.file.Files

class AdminSessionModuleTest {
    private fun config(): ServerConfig = ServerConfig.load(
        mapOf("WECHATSYNC_DATA_DIR" to Files.createTempDirectory("wcss-admin-session").toString())
    )

    @Test
    fun extractToken_prefersAuthorization_thenCookie() {
        val module = AdminSessionModule(AdminAuth(config()))
        assertEquals("abc", module.extractToken("Bearer abc", "cookie"))
        assertEquals("cookie", module.extractToken(null, "cookie"))
        assertEquals("cookie", module.extractToken("Bearer ", "cookie"))
        assertEquals(null, module.extractToken(null, ""))
    }

    @Test
    fun status_usesSameTokenOrder_asApiGuard() {
        val cfg = config()
        val auth = AdminAuth(cfg)
        val module = AdminSessionModule(auth)
        val token = auth.createSession()
        assertFalse(module.status(null, null).authenticated)
        assertTrue(module.status("Bearer $token", null).authenticated)
        assertTrue(module.status(null, token).authenticated)
        // Authorization 优先：无效 Bearer 不回落有效 cookie
        assertFalse(module.status("Bearer invalid", token).authenticated)
        assertFalse(module.status(null, null).passwordSet)
    }

    @Test
    fun login_locksAfterFiveFailures_andRecoversAfterCooldown() {
        val cfg = config()
        var now = 1_000_000L
        val module = AdminSessionModule(AdminAuth(cfg), clock = { now })
        repeat(5) {
            assertEquals(
                AdminSessionModule.LoginOutcome.InvalidCredentials,
                module.login("1.2.3.4", "admin", "wrong", remember = false),
            )
        }
        assertEquals(
            AdminSessionModule.LoginOutcome.RateLimited,
            module.login("1.2.3.4", "admin", "wrong", remember = false),
        )
        // 其他 IP 不受影响
        assertEquals(
            AdminSessionModule.LoginOutcome.InvalidCredentials,
            module.login("5.6.7.8", "admin", "wrong", remember = false),
        )
        now += 5 * 60_000L + 1
        assertEquals(
            AdminSessionModule.LoginOutcome.InvalidCredentials,
            module.login("1.2.3.4", "admin", "wrong", remember = false),
        )
    }

    @Test
    fun login_withValidPassword_issuesCookieAndRespectsRememberTtl() {
        val cfg = config()
        val module = AdminSessionModule(AdminAuth(cfg))
        assertTrue(module.setupPassword(cfg.setupToken!!, "admin", "password123"))

        val outcome = module.login("1.2.3.4", "admin", "password123", remember = false)
        assertTrue(outcome is AdminSessionModule.LoginOutcome.Success)
        outcome as AdminSessionModule.LoginOutcome.Success
        assertEquals(AdminAuth.DEFAULT_SESSION_TTL_SECONDS, outcome.ttlSeconds)
        assertEquals(
            "wcs_session=${outcome.token}; Path=/; HttpOnly; SameSite=Lax; Max-Age=${AdminAuth.DEFAULT_SESSION_TTL_SECONDS}",
            module.cookieHeader(outcome.token, outcome.ttlSeconds, secure = false),
        )
        assertTrue(module.cookieHeader(outcome.token, outcome.ttlSeconds, secure = true).endsWith("; Secure"))
        assertEquals(
            "wcs_session=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0; Secure",
            module.clearCookieHeader(secure = true),
        )

        val remembered = module.login("1.2.3.4", "admin", "password123", remember = true)
        assertTrue(remembered is AdminSessionModule.LoginOutcome.Success)
        assertEquals(
            AdminAuth.REMEMBER_SESSION_TTL_SECONDS,
            (remembered as AdminSessionModule.LoginOutcome.Success).ttlSeconds,
        )
    }

    @Test
    fun webRoutes_acceptsAuthorizationOrCookie_rejectsQueryToken() = testApplication {
        val cfg = config()
        val token = AdminAuth(cfg).createSession()
        application { module(cfg) }

        val byBearer = client.get("/api/web/status") { header("Authorization", "Bearer $token") }
        assertEquals(HttpStatusCode.OK, byBearer.status)
        assertTrue(authenticated(byBearer.bodyAsText()))

        val byCookie = client.get("/api/web/status") { header("Cookie", "wcs_session=$token") }
        assertEquals(HttpStatusCode.OK, byCookie.status)
        assertTrue(authenticated(byCookie.bodyAsText()))

        val byQuery = client.get("/api/web/status?token=$token")
        assertEquals(HttpStatusCode.OK, byQuery.status)
        assertFalse(authenticated(byQuery.bodyAsText()))

        assertEquals(
            HttpStatusCode.OK,
            client.get("/api/web/accounts") { header("Cookie", "wcs_session=$token") }.status,
        )
        assertEquals(
            HttpStatusCode.OK,
            client.get("/api/web/accounts") { header("Authorization", "Bearer $token") }.status,
        )
        assertEquals(HttpStatusCode.Unauthorized, client.get("/api/web/accounts?token=$token").status)
    }

    private fun authenticated(body: String): Boolean =
        Json.parseToJsonElement(body).jsonObject["authenticated"]?.jsonPrimitive?.boolean ?: false
}
