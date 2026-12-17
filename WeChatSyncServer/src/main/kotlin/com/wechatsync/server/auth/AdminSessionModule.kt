package com.wechatsync.server.auth

import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Semaphore

/**
 * 网页管理会话 module：拥有 token 提取（Authorization Bearer → wcs_session cookie，无 query token）、
 * 会话签发/校验入口、cookie header 生成、登录限速与 PBKDF2 并发配额、状态计算。
 * AdminAuth 是其 implementation 中的密码哈希与 HMAC 会话细节；路由只做 HTTP 映射。
 */
class AdminSessionModule(
    private val auth: AdminAuth,
    private val clock: () -> Long = { System.currentTimeMillis() },
    maxPasswordHashes: Int = 4,
) {
    sealed class LoginOutcome {
        data class Success(val token: String, val ttlSeconds: Long) : LoginOutcome()
        object InvalidCredentials : LoginOutcome()
        object RateLimited : LoginOutcome()
        object Busy : LoginOutcome()
    }

    data class SessionStatus(val passwordSet: Boolean, val authenticated: Boolean)

    private class LoginAttempt(var count: Int, var lockedUntil: Long, var lastAccess: Long)

    private val loginAttempts = ConcurrentHashMap<String, LoginAttempt>()
    private val passwordSlots = Semaphore(maxPasswordHashes)

    /** 会话凭据唯一提取顺序：Authorization Bearer 优先，其次 wcs_session cookie。 */
    fun extractToken(authorization: String?, cookieToken: String?): String? {
        val bearer = authorization?.removePrefix("Bearer ")?.trim()?.takeIf { it.isNotEmpty() }
        if (bearer != null) return bearer
        return cookieToken?.trim()?.takeIf { it.isNotEmpty() }
    }

    fun isAuthenticated(authorization: String?, cookieToken: String?): Boolean {
        val token = extractToken(authorization, cookieToken) ?: return false
        return auth.validateSession(token)
    }

    fun status(authorization: String?, cookieToken: String?): SessionStatus =
        SessionStatus(
            passwordSet = auth.isPasswordSet,
            authenticated = isAuthenticated(authorization, cookieToken),
        )

    fun setupPassword(setupToken: String, username: String, password: String): Boolean =
        auth.setupPassword(setupToken, username, password)

    fun login(ip: String, username: String, password: String, remember: Boolean): LoginOutcome {
        val now = clock()
        pruneAttempts(now)
        val attempt = loginAttempts.computeIfAbsent(ip) { LoginAttempt(0, 0L, now) }
        val locked = synchronized(attempt) {
            attempt.lastAccess = now
            attempt.lockedUntil > now
        }
        if (locked) return LoginOutcome.RateLimited

        // PBKDF2 600k 哈希为 CPU 密集操作：全局并发配额，防分布式来源饱和
        if (!passwordSlots.tryAcquire()) return LoginOutcome.Busy
        val verified = try {
            auth.verifyCredentials(username, password)
        } finally {
            passwordSlots.release()
        }
        if (!verified) {
            synchronized(attempt) {
                attempt.count++
                if (attempt.count >= MAX_ATTEMPTS) {
                    attempt.lockedUntil = now + LOCK_DURATION_MS
                    attempt.count = 0
                }
            }
            return LoginOutcome.InvalidCredentials
        }

        loginAttempts.remove(ip)
        val ttl = if (remember) {
            AdminAuth.REMEMBER_SESSION_TTL_SECONDS
        } else {
            AdminAuth.DEFAULT_SESSION_TTL_SECONDS
        }
        return LoginOutcome.Success(auth.createSession(ttl), ttl)
    }

    fun cookieHeader(token: String, maxAgeSeconds: Long, secure: Boolean): String {
        val secureSuffix = if (secure) "; Secure" else ""
        return "wcs_session=$token; Path=/; HttpOnly; SameSite=Lax; Max-Age=$maxAgeSeconds$secureSuffix"
    }

    fun clearCookieHeader(secure: Boolean): String = cookieHeader("", 0, secure)

    private fun pruneAttempts(now: Long) {
        if (loginAttempts.size <= 1024) return
        val cutoff = now - 10 * 60_000L
        loginAttempts.entries.removeIf { it.value.lastAccess < cutoff }
    }

    companion object {
        private const val MAX_ATTEMPTS = 5
        private const val LOCK_DURATION_MS = 5 * 60_000L
    }
}
