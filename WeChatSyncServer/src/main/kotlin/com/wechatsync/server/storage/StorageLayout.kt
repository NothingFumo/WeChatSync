package com.wechatsync.server.storage

import java.nio.file.Path

/**
 * 服务器数据落盘布局(均位于 dataDir 下,可通过 WECHATSYNC_DATA_DIR 覆盖):
 *
 * ```
 * data/
 * ├── server.properties          ← token/密码哈希(私有,勿提交)
 * └── accounts/<wxid>/
 *     ├── mirror/<relpath>       ← 文件镜像:与源 xwechat_files 相对路径逐字节一致
 *     ├── db/<dbrelpath>.sqlite  ← 行级同步重建的 SQLCipher 加密库（无明文副本）
 *     └── keys/<时间戳>.txt       ← 密钥版本化(追加不覆盖)
 * ```
 */
class StorageLayout(val dataDir: Path) {

    val accountsDir: Path = dataDir.resolve("accounts")

    companion object {
        /** 账号标识白名单:字母数字下划线连字符,拒绝路径分隔符/点/盘符 */
        val ACCOUNT_PATTERN = Regex("^[0-9a-zA-Z_-]{1,64}$")

        /** 媒体 md5 白名单:32 位小写 hex */
        val MD5_PATTERN = Regex("^[0-9a-f]{32}$")

        /** 分片上传 ID 白名单 */
        val UPLOAD_ID_PATTERN = Regex("^[0-9a-zA-Z_-]{1,64}$")

        fun isValidAccount(wxid: String): Boolean = ACCOUNT_PATTERN.matches(wxid)
    }

    fun accountDir(wxid: String): Path = accountsDir.resolve(wxid)

    /** 文件镜像根:镜像相对路径直接 resolve 到此目录下 */
    fun mirrorDir(wxid: String): Path = accountDir(wxid).resolve("mirror")

    /** 行级重建库目录:微信 db 相对路径(如 db_storage/message/message_0.db)映射为 <path>.sqlite */
    fun dbDir(wxid: String): Path = accountDir(wxid).resolve("db")

    /** 密钥版本化目录 */
    fun keysDir(wxid: String): Path = accountDir(wxid).resolve("keys")

    /**
     * 将客户端相对路径安全映射到镜像目录。
     * 拒绝绝对路径、上级目录穿越;统一正斜杠。
     * @return 映射后的目标路径,非法路径返回 null
     */
    fun resolveMirrorTarget(wxid: String, relativePath: String): Path? {
        val normalized = relativePath.replace('\\', '/').trim('/')
        if (normalized.isEmpty()) return null
        if (normalized.startsWith("/")) return null
        val parts = normalized.split('/')
        if (parts.any { it == ".." || it.isEmpty() || it == "." }) return null
        var target = mirrorDir(wxid)
        for (part in parts) {
            target = target.resolve(part)
        }
        return target.normalize().takeIf { it.startsWith(mirrorDir(wxid)) }
    }

    /** 微信数据库相对路径 → 重建库文件路径;同样防穿越 */
    fun resolveDbTarget(wxid: String, dbRelativePath: String): Path? {
        val normalized = dbRelativePath.replace('\\', '/').trim('/')
        if (normalized.isEmpty()) return null
        val safe = normalized.removeSuffix(".sqlite") + ".sqlite"
        val parts = safe.split('/')
        if (parts.any { it == ".." || it.isEmpty() || it == "." }) return null
        var target = dbDir(wxid)
        for (part in parts) {
            target = target.resolve(part)
        }
        return target.normalize().takeIf { it.startsWith(dbDir(wxid)) }
    }
}
