package com.wechatsync.server.web

import com.wechatsync.server.db.ReplicaStore
import java.nio.file.Path
import java.security.MessageDigest
import org.slf4j.LoggerFactory

internal data class ContactMeta(
    val name: String,
    val category: String?,
    val avatarMd5: String?,
)

/**
 * 请求级读上下文：一次 HTTP 查询只创建一次，模块内部在多个查询路径间共享
 * 联系人元数据、自身 Name2Id rowid 与消息表分片定位结果，不跨请求缓存。
 */
internal class ReplicaReadContext(
    private val replicaStore: ReplicaStore,
    val wxid: String,
) {
    private val log = LoggerFactory.getLogger("ReplicaReadContext")
    private val candidatesCache = HashMap<String, List<Path>>()

    val contactMap: Map<String, ContactMeta> by lazy { loadContactMeta() }
    val myRowId: Long? by lazy { loadMyRowId() }

    fun messageCandidates(session: String): List<Path> = candidatesCache.getOrPut(session) {
        val table = messageTable(session)
        val indexed = replicaStore.messageDbForTable(wxid, table)
        if (indexed != null) listOf(indexed) else replicaStore.listMessageDbs(wxid)
    }

    fun messageDbs(): List<Path> = replicaStore.listMessageDbs(wxid)

    fun messageTable(session: String): String = "Msg_${md5Hex(session)}"

    private fun loadContactMeta(): Map<String, ContactMeta> {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db") ?: return emptyMap()
        return db.use { conn ->
            runCatching {
                conn.query(
                    """SELECT c.username,
                              COALESCE(NULLIF(c.remark,''), NULLIF(c.nick_name,''), c.username) AS name,
                              c.head_img_md5 AS avatar_md5,
                              b.type AS biz_type
                       FROM contact c LEFT JOIN biz_info b ON b.username = c.username"""
                ).mapNotNull { row ->
                    val username = row["username"] as? String ?: return@mapNotNull null
                    val bizType = (row["biz_type"] as? Number)?.toInt()
                    val category = when {
                        bizType == null -> null
                        bizType == 1 -> "service"
                        else -> "subscription"
                    }
                    username to ContactMeta(
                        row["name"] as? String ?: username,
                        category,
                        (row["avatar_md5"] as? String)?.takeIf { it.isNotBlank() },
                    )
                }.toMap()
            }.onFailure { e -> log.warn("联系人元数据加载失败: {}", e.message) }.getOrDefault(emptyMap())
        }
    }

    private fun loadMyRowId(): Long? {
        val myWxid = cleanWxid(wxid) ?: return null
        for (dbPath in replicaStore.listMessageDbs(wxid)) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                val found = runCatching {
                    c.queryOne("SELECT rowid AS rid FROM Name2Id WHERE user_name = ? LIMIT 1", listOf(myWxid))
                        ?.get("rid") as? Number
                }.getOrNull()
                if (found != null) return found.toLong()
            }
        }
        return null
    }

    private fun cleanWxid(accountId: String): String? {
        val m = Regex("""^(wxid_[0-9a-zA-Z]+?)_[0-9a-zA-Z]{4}$""").find(accountId)
        return m?.groupValues?.get(1) ?: accountId
    }

    private fun md5Hex(input: String): String {
        val md = MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
