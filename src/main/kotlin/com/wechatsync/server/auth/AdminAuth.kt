package com.wechatsync.server.auth

import com.wechatsync.server.config.ServerConfig
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap

/**
 * 网页端管理认证:密码登录 + 会话 token。
 *
 * - 密码以 PBKDF2WithHmacSHA256 哈希(随机盐,4096 轮)存于 server.properties,不落明文;
 * - 登录成功后签发随机会话 token(内存态,服务重启失效,过期 7 天);
 * - 首次启动未设密码时,凭一次性 setupToken 设置管理密码。
 */
class AdminAuth(private val config: ServerConfig) {

    private data class Session(val token: String, val expiresAt: Instant)

    private val sessions = ConcurrentHashMap<String, Session>()
    private val random = SecureRandom()

    val isPasswordSet: Boolean get() = config.adminPasswordHash != null

    val setupToken: String? get() = config.setupToken

    /** 校验一次性 setup token 并设置管理密码;成功消费后 setupToken 删除 */
    fun setupPassword(setupToken: String, password: String): Boolean {
        if (password.length < 8) return false
        val expected = config.setupToken ?: return false
        if (!MessageDigest.isEqual(expected.toByteArray(), setupToken.toByteArray())) return false
        val salt = ByteArray(16).also { random.nextBytes(it) }
        val hash = pbkdf2(password.toCharArray(), salt, 4096, 32)
        config.saveProp("adminPasswordHash", hash.joinToString("") { "%02x".format(it) })
        config.saveProp("adminSalt", salt.joinToString("") { "%02x".format(it) })
        config.saveProp("setupToken", null)
        return true
    }

    fun verifyPassword(password: String): Boolean {
        val saltHex = config.adminSalt ?: return false
        val expectedHex = config.adminPasswordHash ?: return false
        val salt = saltHex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        val actual = pbkdf2(password.toCharArray(), salt, 4096, 32)
        val expected = expectedHex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        return MessageDigest.isEqual(expected, actual)
    }

    fun createSession(): String {
        val token = ServerConfig.generateToken(32)
        sessions[token] = Session(token, Instant.now().plusSeconds(7 * 24 * 3600))
        return token
    }

    fun validateSession(token: String): Boolean {
        val s = sessions[token] ?: return false
        if (s.expiresAt.isBefore(Instant.now())) {
            sessions.remove(token)
            return false
        }
        return true
    }

    fun revokeSession(token: String) {
        sessions.remove(token)
    }

    private fun pbkdf2(password: CharArray, salt: ByteArray, iterations: Int, keyLength: Int): ByteArray {
        val spec = javax.crypto.spec.PBEKeySpec(password, salt, iterations, keyLength * 8)
        val factory = javax.crypto.SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256")
        return factory.generateSecret(spec).encoded
    }
}
