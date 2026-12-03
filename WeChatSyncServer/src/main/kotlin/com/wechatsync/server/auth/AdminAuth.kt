package com.wechatsync.server.auth

import com.wechatsync.server.config.ServerConfig
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap

/**
 * 网页端管理认证:密码登录 + 无状态签名会话。
 *
 * - 密码以 PBKDF2WithHmacSHA256 哈希(随机盐,600k 轮)存于 server.properties,不落明文;
 * - 登录后签发 `exp.passwordVersion.hmac` 形式的会话 token(写入 HttpOnly cookie);
 *   签名密钥持久化在 server.properties,服务重启后会话仍有效;
 * - 修改密码会改变 passwordVersion,既有会话自动失效;
 * - 首次启动未设密码时,凭一次性 setupToken 设置管理密码。
 */
class AdminAuth(private val config: ServerConfig) {

    private val random = SecureRandom()
    private val secret: ByteArray by lazy { config.adminSessionSecret.toByteArray(Charsets.UTF_8) }

    companion object {
        /** OWASP 2023 建议 PBKDF2-HMAC-SHA256 ≥ 600k 迭代 */
        const val PBKDF2_ITERATIONS = 600_000
        const val DEFAULT_SESSION_TTL_SECONDS = 7L * 24 * 3600
        const val REMEMBER_SESSION_TTL_SECONDS = 30L * 24 * 3600
    }

    val isPasswordSet: Boolean get() = config.adminPasswordHash != null

    val setupToken: String? get() = config.setupToken

    /** 校验一次性 setup token 并设置管理员账户与密码;成功消费后 setupToken 删除(互斥防双请求竞态) */
    fun setupPassword(setupToken: String, username: String, password: String): Boolean = synchronized(this) {
        if (password.length < 8) return@synchronized false
        val name = username.trim()
        if (!name.matches(Regex("[A-Za-z0-9_-]{1,32}"))) return@synchronized false
        val expected = config.setupToken ?: return@synchronized false
        if (!MessageDigest.isEqual(expected.toByteArray(), setupToken.toByteArray())) return@synchronized false
        val salt = ByteArray(16).also { random.nextBytes(it) }
        val hash = pbkdf2(password.toCharArray(), salt, PBKDF2_ITERATIONS, 32)
        config.saveProp("adminPasswordHash", hash.joinToString("") { "%02x".format(it) })
        config.saveProp("adminSalt", salt.joinToString("") { "%02x".format(it) })
        config.saveProp("adminPbkdf2Iterations", PBKDF2_ITERATIONS.toString())
        config.saveProp("adminUsername", name)
        config.saveProp("setupToken", null)
        true
    }

    /** 账户密码登录:先比对账户名(常量时间),再走 PBKDF2 密码校验。 */
    fun verifyCredentials(username: String, password: String): Boolean {
        val expected = config.adminUsername.toByteArray(Charsets.UTF_8)
        val actual = username.trim().toByteArray(Charsets.UTF_8)
        if (!MessageDigest.isEqual(expected, actual)) return false
        return verifyPassword(password)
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

    /**
     * 签发无状态会话 token：`exp.passwordVersion.hmac`。
     * passwordVersion 由当前密码哈希派生，改密后既有 token 立即失效。
     */
    fun createSession(ttlSeconds: Long = DEFAULT_SESSION_TTL_SECONDS): String {
        val expiresAt = Instant.now().plusSeconds(ttlSeconds).epochSecond
        val payload = "$expiresAt.${config.adminUsername}.${passwordVersion()}"
        return "$payload.${hmacHex(payload)}"
    }

    fun validateSession(token: String): Boolean {
        val parts = token.split('.')
        if (parts.size != 4) return false
        val expiresAt = parts[0].toLongOrNull() ?: return false
        if (expiresAt < Instant.now().epochSecond) return false
        if (parts[1] != config.adminUsername) return false
        if (parts[2] != passwordVersion()) return false
        val expected = hmacHex("${parts[0]}.${parts[1]}.${parts[2]}")
        return MessageDigest.isEqual(expected.toByteArray(Charsets.UTF_8), parts[3].toByteArray(Charsets.UTF_8))
    }

    /** 无状态签名会话：退出由清除 cookie 完成，服务端无需吊销单条 token。 */
    fun revokeSession(token: String) {
        // no-op
    }

    /** 当前密码指纹：改密 / 首次设密后既有会话自动失效。 */
    private fun passwordVersion(): String {
        val hash = config.adminPasswordHash ?: return "0"
        val salt = config.adminSalt ?: ""
        val digest = MessageDigest.getInstance("SHA-256")
            .digest("$hash:$salt".toByteArray(Charsets.UTF_8))
        return digest.take(8).joinToString("") { "%02x".format(it.toInt() and 0xFF) }
    }

    private fun hmacHex(payload: String): String {
        val mac = javax.crypto.Mac.getInstance("HmacSHA256")
        mac.init(javax.crypto.spec.SecretKeySpec(secret, "HmacSHA256"))
        return mac.doFinal(payload.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
    }

    private fun pbkdf2(password: CharArray, salt: ByteArray, iterations: Int, keyLength: Int): ByteArray {
        val spec = javax.crypto.spec.PBEKeySpec(password, salt, iterations, keyLength * 8)
        val factory = javax.crypto.SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256")
        return factory.generateSecret(spec).encoded
    }
}
