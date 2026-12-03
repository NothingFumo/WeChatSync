package com.wechatsync.server.config

import java.nio.file.Files
import java.nio.file.Path
import java.security.SecureRandom
import java.util.Properties
import kotlin.io.path.createDirectories
import kotlin.io.path.exists
import kotlin.io.path.writeText

/**
 * 服务器配置。
 *
 * 来源优先级:环境变量 > data/server.properties 持久化值 > 自动生成。
 * - WECHATSYNC_PORT / WECHATSYNC_HOST:监听地址(默认 0.0.0.0:5032,局域网可访问)
 * - WECHATSYNC_DATA_DIR:数据根目录(默认 ./data)
 * - WECHATSYNC_SERVER_TOKEN:同步 API Bearer token;未设置时自动生成并持久化
 */
data class ServerConfig(
    val port: Int,
    val host: String,
    val dataDir: Path,
    val syncToken: String,
    /** 本次启动是否新生成 token(仅首次打印) */
    val syncTokenFresh: Boolean = false,
) {
    val propertiesFile: Path = dataDir.resolve("server.properties")

    /** 一次性初始化 token:未设置管理密码时存在,网页端凭它设置密码后消费删除 */
    val setupToken: String? get() = props().getProperty("setupToken")

    val adminPasswordHash: String? get() = props().getProperty("adminPasswordHash")
    val adminSalt: String? get() = props().getProperty("adminSalt")

    /** 管理员账户名（默认 admin；首次初始化时可自定义）。 */
    val adminUsername: String get() = props().getProperty("adminUsername") ?: "admin"

    /** 会话 cookie 的 HMAC 签名密钥；首次使用生成并持久化，重启后会话仍有效。 */
    val adminSessionSecret: String
        get() {
            val existing = props().getProperty("adminSessionSecret")
            if (!existing.isNullOrBlank()) return existing
            val generated = generateToken(32)
            saveProp("adminSessionSecret", generated)
            return generated
        }

    private val propsCache = mutableMapOf<Path, Properties>()

    fun props(): Properties = propsCache.getOrPut(propertiesFile) {
        Properties().apply {
            if (propertiesFile.exists()) Files.newInputStream(propertiesFile).use { load(it) }
        }
    }

    fun saveProp(key: String, value: String?) {
        val p = props()
        if (value == null) p.remove(key) else p.setProperty(key, value)
        persist()
    }

    fun persist() {
        val p = props()
        Files.newOutputStream(propertiesFile).use { p.store(it, "WeChatSyncServer 私有配置;勿提交到版本库") }
    }

    companion object {
        private val random = SecureRandom()

        fun load(env: Map<String, String> = System.getenv()): ServerConfig {
            val port = env["WECHATSYNC_PORT"]?.toIntOrNull() ?: 5032
            val host = env["WECHATSYNC_HOST"]?.takeIf { it.isNotBlank() } ?: "0.0.0.0"
            val dataDir = Path.of(env["WECHATSYNC_DATA_DIR"]?.takeIf { it.isNotBlank() } ?: "data")
                .toAbsolutePath()
            dataDir.createDirectories()
            restrictDirectoryAccess(dataDir)

            val cfg = ServerConfig(port = port, host = host, dataDir = dataDir, syncToken = "")
            val props = cfg.props()

            val tokenFromEnv = env["WECHATSYNC_SERVER_TOKEN"]?.takeIf { it.isNotBlank() }
            val existingToken = props.getProperty("syncToken")
            val token = tokenFromEnv ?: existingToken
                ?: generateToken(48).also { props.setProperty("syncToken", it) }
            val tokenFresh = tokenFromEnv == null && existingToken == null

            // 首次启动且未设置管理密码:生成一次性 setup token
            if (props.getProperty("adminPasswordHash") == null && props.getProperty("setupToken") == null) {
                props.setProperty("setupToken", generateToken(32))
            }
            cfg.persist()

            return cfg.copy(syncToken = token, syncTokenFresh = tokenFresh)
        }

        fun generateToken(bytes: Int): String {
            val buf = ByteArray(bytes)
            random.nextBytes(buf)
            return buf.joinToString("") { "%02x".format(it) }
        }
    }
}

/** 数据目录收紧为仅当前用户可访问(Windows ACL;其他平台忽略)。保留 SYSTEM 与 Administrators,避免换账户运行被拒。 */
private fun restrictDirectoryAccess(dir: Path) {
    val log = org.slf4j.LoggerFactory.getLogger("ServerConfig")
    runCatching {
        val view = Files.getFileAttributeView(dir, java.nio.file.attribute.AclFileAttributeView::class.java)
            ?: return runCatching { log.warn("ACL 加固跳过:当前平台不支持 AclFileAttributeView") }.let { return }
        val owner = view.owner
        val system = runCatching {
            java.nio.file.attribute.UserPrincipalLookupService::class.java
                .getMethod("lookupPrincipalByName", String::class.java)
                .invoke(view, "SYSTEM") as java.nio.file.attribute.UserPrincipal
        }.getOrNull()
        val admins = runCatching {
            java.nio.file.attribute.UserPrincipalLookupService::class.java
                .getMethod("lookupPrincipalByName", String::class.java)
                .invoke(view, "BUILTIN\\Administrators") as java.nio.file.attribute.UserPrincipal
        }.getOrNull()
        val allPerms = java.nio.file.attribute.AclEntryPermission.values().toSet()
        val entries = buildList {
            add(java.nio.file.attribute.AclEntry.newBuilder()
                .setType(java.nio.file.attribute.AclEntryType.ALLOW)
                .setPrincipal(owner).setPermissions(allPerms).build())
            system?.let { add(java.nio.file.attribute.AclEntry.newBuilder()
                .setType(java.nio.file.attribute.AclEntryType.ALLOW)
                .setPrincipal(it).setPermissions(allPerms).build()) }
            admins?.let { add(java.nio.file.attribute.AclEntry.newBuilder()
                .setType(java.nio.file.attribute.AclEntryType.ALLOW)
                .setPrincipal(it).setPermissions(allPerms).build()) }
        }
        view.acl = entries
        log.info("数据目录 ACL 已收紧(owner + SYSTEM + Administrators): {}", dir)
    }.onFailure { e ->
        log.warn("ACL 加固失败(继续运行): {}", e.message)
    }
}
