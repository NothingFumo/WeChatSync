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

    companion object {
        /** OWASP 2023 建议 PBKDF2-HMAC-SHA256 ≥ 600k 迭代 */
        const val PBKDF2_ITERATIONS = 600_000
    }

    val isPasswordSet: Boolean get() = config.adminPasswordHash != null

    val setupToken: String? get() = config.setupToken

    /** 校验一次性 setup token 并设置管理密码;成功消费后 setupToken 删除(互斥防双请求竞态) */
    fun setupPassword(setupToken: String, password: String): Boolean = synchronized(this) {
        if (password.length < 8) return@synchronized false
        val expected = config.setupToken ?: return@synchronized false
        if (!MessageDigest.isEqual(expected.toByteArray(), setupToken.toByteArray())) return@synchronized false
        val salt = ByteArray(16).also { random.nextBytes(it) }
        val hash = pbkdf2(password.toCharArray(), salt, PBKDF2_ITERATIONS, 32)
        config.saveProp("adminPasswordHash", hash.joinToString("") { "%02x".format(it) })
        config.saveProp("adminSalt", salt.joinToString("") { "%02x".format(it) })
        config.saveProp("adminPbkdf2Iterations", PBKDF2_ITERATIONS.toString())
        config.saveProp("setupToken", null)
        true
    }

    /** 登录校验;历史参数(4096 轮)哈希兼容:成功时用新参数重哈希回写 */
    fun verifyPassword(password: String): Boolean {
        val saltHex = config.adminSalt ?: return false
        val expectedHex = config.adminPasswordHash ?: return false
        val salt = saltHex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        val iterations = config.props().getProperty("adminPbkdf2Iterations")?.toIntOrNull() ?: 4096
        val actual = pbkdf2(password.toCharArray(), salt, iterations, 32)
        val expected = expectedHex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
        val ok = MessageDigest.isEqual(expected, actual)
        if (ok && iterations != PBKDF2_ITERATIONS) {
            // 历史参数哈希升级:重哈希回写
            runCatching {
                val upgraded = pbkdf2(password.toCharArray(), salt, PBKDF2_ITERATIONS, 32)
                config.saveProp("adminPasswordHash", upgraded.joinToString("") { "%02x".format(it) })
                config.saveProp("adminPbkdf2Iterations", PBKDF2_ITERATIONS.toString())
            }
        }
        return ok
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
