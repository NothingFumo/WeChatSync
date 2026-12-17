package com.wechatsync.server.web

import com.wechatsync.server.db.ReplicaSchema
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import kotlinx.serialization.Serializable

@Serializable
data class AccountInfo(
    val wxid: String,
    val hasKeys: Boolean,
    val sessionCount: Int,
    val nickname: String? = null,
    val avatarMd5: String? = null,
)

@Serializable
data class SessionDto(
    val username: String,
    val displayName: String,
    val type: Int,
    val summary: String?,
    val lastTimestamp: Long?,
    val sortTimestamp: Long?,
    val lastMsgType: Int?,
    val unreadCount: Int?,
    val avatarMd5: String?,
    /** 公众号分类：`subscription`(订阅号) / `service`(服务号)；非公众号为 null。 */
    val category: String? = null,
    val lastSenderDisplayName: String? = null,
    val draft: String? = null,
)


@Serializable
data class MessagePage(val messages: List<MessageDto>, val nextBefore: Long?)

@Serializable
data class ProfileDto(
    val wxid: String,
    val nickname: String? = null,
    val alias: String? = null,
    val description: String? = null,
    val avatarMd5: String? = null,
)

@Serializable
data class ContactDto(
    val username: String,
    val displayName: String,
    val localType: Int?,
    val avatarMd5: String?,
    val remark: String? = null,
    val nickname: String? = null,
    val alias: String? = null,
    val description: String? = null,
    /** 微信已算好的拼音（全拼 + 首字母，含备注），用于联系人搜索的拼音匹配。 */
    val pinyin: String? = null,
)

@Serializable
data class MomentMediaDto(val url: String, val thumb: String?, val key: String?, val token: String?, val kind: String)

@Serializable
data class MomentAuthorDto(
    val username: String,
    val displayName: String,
    val avatarMd5: String? = null,
    val postCount: Int = 0,
    val latestTime: Long = 0L,
)

@Serializable
data class MomentLikeDto(val nickname: String, val userName: String)

@Serializable
data class MomentCommentDto(
    val id: String,
    val nickname: String,
    val userName: String,
    val content: String,
    val createTime: Long?,
    val refCommentId: String?,
    val refNickname: String?,
)

@Serializable
data class MomentLocationDto(val name: String, val latitude: Double, val longitude: Double)

@Serializable
data class MomentDto(
    val tid: Long,
    /** 发布时间(秒)。tid 高 41 位为毫秒时间戳：`tid ushr 23`。 */
    val createTime: Long,
    val userName: String,
    /** 发布者昵称（朋友圈 XML 内的 nickname），缺失为 null。 */
    val nickname: String?,
    /** 发布者头像 md5（contact.head_img_md5），缺失为 null。 */
    val avatarMd5: String?,
    val text: String?,
    val urls: List<String>,
    /** 媒体项（含解密 key 与 image/video 类型）。 */
    val media: List<MomentMediaDto>,
    val likes: List<MomentLikeDto>,
    val comments: List<MomentCommentDto>,
    val location: MomentLocationDto?,
)

/**
 * 网页端账号级数据查询：全部读取服务器端加密重建库（SQLCipher，dbKey 同微信库）。
 * 查询失败直接抛出，由 StatusPages 映射 500（不再静默返回空列表）；
 * 朋友圈的 from/to 过滤下推 SQL，kind 过滤经显式游标分页（不使用 limit*5 启发式）。
 * 消息分页/搜索归 MessageReader（ADR-0017），朋友圈行投影归 MomentProjection。
 */
class WebQueries(private val layout: StorageLayout, private val replicaStore: ReplicaStore) {

    fun accounts(): List<AccountInfo> {
        val dir = layout.accountsDir
        if (!Files.isDirectory(dir)) return emptyList()
        return Files.list(dir).use { s ->
            s.filter { Files.isDirectory(it) }
                .map { it.fileName.toString() }
                .sorted()
                .map { wxid ->
                    val self = accountSelf(wxid)
                    AccountInfo(
                        wxid = wxid,
                        hasKeys = Files.isDirectory(layout.keysDir(wxid)) &&
                            Files.list(layout.keysDir(wxid)).use { st -> st.findAny().isPresent },
                        sessionCount = sessions(wxid).size,
                        nickname = self.first,
                        avatarMd5 = self.second,
                    )
                }.toList()
        }
    }

    /** 账号自身的昵称与头像 md5（contact 表中 username = wxid 的 self 行）。 */
    private fun accountSelf(wxid: String): Pair<String?, String?> {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db") ?: return null to null
        return db.use { conn ->
            val row = conn.queryOne(
                "SELECT nick_name, head_img_md5 FROM contact WHERE username = ? LIMIT 1",
                listOf(wxid),
            )
            ((row?.get("nick_name") as? String)?.takeIf { it.isNotBlank() }) to
                ((row?.get("head_img_md5") as? String)?.takeIf { it.isNotBlank() })
        }
    }

    /** 当前账号自身资料（contact 表中 username = wxid 的 self 行）。 */
    fun profile(wxid: String): ProfileDto {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db")
        val row = db?.use { conn ->
            conn.queryOne(
                "SELECT nick_name, alias, description, head_img_md5 FROM contact WHERE username = ? LIMIT 1",
                listOf(wxid),
            )
        }
        return ProfileDto(
            wxid = wxid,
            nickname = (row?.get("nick_name") as? String)?.takeIf { it.isNotBlank() },
            alias = (row?.get("alias") as? String)?.takeIf { it.isNotBlank() },
            description = (row?.get("description") as? String)?.takeIf { it.isNotBlank() },
            avatarMd5 = (row?.get("head_img_md5") as? String)?.takeIf { it.isNotBlank() },
        )
    }

    // ---- 会话 ----

    fun sessions(wxid: String): List<SessionDto> {
        val db = replicaStore.openRead(wxid, "db_storage/session/session.db") ?: return emptyList()
        val contactMap = ReplicaReadContext(replicaStore, wxid).contactMap
        return db.use { conn ->
            conn.query(
                """SELECT username, type, unread_count, summary, last_timestamp,
                          sort_timestamp, last_msg_type, last_sender_display_name, draft
                   FROM SessionTable
                   WHERE is_hidden IS NULL OR is_hidden != 1
                   ORDER BY COALESCE(sort_timestamp, 0) DESC"""
            ).mapNotNull { row ->
                val username = row["username"] as? String ?: return@mapNotNull null
                val meta = contactMap[username]
                SessionDto(
                    username = username,
                    displayName = meta?.name ?: holderName(username) ?: username,
                    type = (row["type"] as? Number)?.toInt() ?: 0,
                    summary = row["summary"] as? String,
                    lastTimestamp = (row["last_timestamp"] as? Number)?.toLong(),
                    sortTimestamp = (row["sort_timestamp"] as? Number)?.toLong(),
                    lastMsgType = (row["last_msg_type"] as? Number)?.toInt(),
                    unreadCount = (row["unread_count"] as? Number)?.toInt(),
                    avatarMd5 = meta?.avatarMd5,
                    lastSenderDisplayName = (row["last_sender_display_name"] as? String)?.takeIf { it.isNotBlank() },
                    draft = (row["draft"] as? String)?.takeIf { it.isNotBlank() },
                    category = when {
                        username == "brandsessionholder" -> "subscription"
                        username == "brandservicesessionholder" -> "service"
                        else -> meta?.category
                    },
                )
            }
        }
    }

    private fun holderName(username: String): String? = when (username) {
        "brandsessionholder" -> "订阅号"
        "brandservicesessionholder" -> "服务号"
        else -> null
    }

    private val PINYIN_COLUMNS = listOf(
        "pin_yin_initial",
        "quan_pin",
        "remark_pin_yin_initial",
        "remark_quan_pin",
    )

    fun contacts(wxid: String): List<ContactDto> {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db") ?: return emptyList()
        return db.use { conn ->
            // 拼音列由微信预先算好（全拼 + 首字母，备注另有独立列），直接读，不用自己转拼音。
            // 老库可能缺列，按实际列裁剪，避免整条查询失败。
            val columns = conn.query("PRAGMA table_info(contact)")
                .mapNotNull { it["name"] as? String }
                .toSet()
            val pinyinColumns = PINYIN_COLUMNS.filter { it in columns }
            val select = (
                listOf("username", "local_type", "remark", "nick_name", "alias", "description", "head_img_md5") +
                    pinyinColumns
                ).joinToString(", ")
            conn.query(
                """SELECT $select
                   FROM contact
                   WHERE username IS NOT NULL AND (delete_flag IS NULL OR delete_flag = 0)
                   ORDER BY COALESCE(NULLIF(remark,''), nick_name, username) COLLATE NOCASE"""
            ).mapNotNull { row ->
                val username = row["username"] as? String ?: return@mapNotNull null
                val remark = (row["remark"] as? String)?.takeIf { it.isNotBlank() }
                val nick = (row["nick_name"] as? String)?.takeIf { it.isNotBlank() }
                val alias = (row["alias"] as? String)?.takeIf { it.isNotBlank() }
                val description = (row["description"] as? String)?.takeIf { it.isNotBlank() }
                val fallback = if (username.endsWith("@chatroom", ignoreCase = true)) "群聊" else username
                ContactDto(
                    username = username,
                    displayName = remark ?: nick ?: fallback,
                    localType = (row["local_type"] as? Number)?.toInt(),
                    avatarMd5 = row["head_img_md5"] as? String,
                    remark = remark,
                    nickname = nick,
                    alias = alias,
                    description = description,
                    pinyin = pinyinColumns
                        .mapNotNull { row[it] as? String }
                        .filter { it.isNotBlank() }
                        .joinToString(" ")
                        .ifBlank { null },
                )
            }
        }
    }

    // ---- 朋友圈 ----

    fun moments(
        wxid: String,
        before: Long?,
        limit: Int,
        q: String? = null,
        author: String? = null,
        from: Long? = null,
        to: Long? = null,
        kind: String? = null,
    ): List<MomentDto> {
        val db = replicaStore.openRead(wxid, "db_storage/sns/sns.db") ?: return emptyList()
        val contacts = ReplicaReadContext(replicaStore, wxid).contactMap
        return db.use { conn ->
            val hasArchive = conn.query(
                "SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name = ? LIMIT 1",
                listOf(ReplicaSchema.SNS_ARCHIVE_TABLE),
            ).isNotEmpty()
            val where = mutableListOf<String>()
            val whereParams = mutableListOf<Any?>()
            if (before != null) {
                where += "tid < ?"
                whereParams += before
            }
            if (!author.isNullOrBlank()) {
                where += "user_name = ?"
                whereParams += author
            }
            if (!q.isNullOrBlank()) {
                where += "content LIKE ?"
                whereParams += "%$q%"
            }
            // tid 高 41 位为毫秒时间戳：createTime >= from 等价于 tid >= from*1000<<23
            if (from != null) {
                where += "tid >= ?"
                whereParams += (from * 1000L) shl 23
            }
            if (to != null) {
                where += "tid < ?"
                whereParams += ((to + 1) * 1000L) shl 23
            }

            fun queryPage(cursorTid: Long?, pageSize: Int): List<Triple<Long, String, String?>> {
                val pageWhere = ArrayList<String>(where)
                val pageParams = ArrayList<Any?>(whereParams)
                if (cursorTid != null) {
                    pageWhere += "tid < ?"
                    pageParams += cursorTid
                }
                val sql = if (hasArchive) {
                    buildString {
                        append("SELECT tid, user_name, content FROM (")
                        append("SELECT tid, user_name, content FROM \"SnsTimeLine\"")
                        if (pageWhere.isNotEmpty()) append(" WHERE ").append(pageWhere.joinToString(" AND "))
                        append(" UNION ALL ")
                        append("SELECT a.tid, a.user_name, a.content FROM \"${ReplicaSchema.SNS_ARCHIVE_TABLE}\" a")
                        append(" WHERE NOT EXISTS (SELECT 1 FROM \"SnsTimeLine\" m WHERE m.tid = a.tid)")
                        if (pageWhere.isNotEmpty()) append(" AND ").append(pageWhere.joinToString(" AND "))
                        append(") ORDER BY tid DESC LIMIT ?")
                    }
                } else {
                    buildString {
                        append("SELECT tid, user_name, content FROM \"SnsTimeLine\"")
                        if (pageWhere.isNotEmpty()) append(" WHERE ").append(pageWhere.joinToString(" AND "))
                        append(" ORDER BY tid DESC LIMIT ?")
                    }
                }
                val params = if (hasArchive) pageParams + pageParams + pageSize else pageParams + pageSize
                return conn.query(sql, params).mapNotNull { row ->
                    val tid = (row["tid"] as? Number)?.toLong() ?: return@mapNotNull null
                    val userName = row["user_name"] as? String ?: ""
                    Triple(tid, userName, row["content"] as? String)
                }
            }

            val results = ArrayList<MomentDto>()
            val kindFilter = kind?.takeIf { it.isNotBlank() && it != "all" }
            var cursorTid: Long? = null
            while (results.size < limit) {
                val pageSize = if (kindFilter == null) limit else maxOf(limit, 20)
                val rows = queryPage(cursorTid, pageSize)
                if (rows.isEmpty()) break
                for ((tid, userName, content) in rows) {
                    val moment = MomentProjection.toDto(
                        tid = tid,
                        userName = userName,
                        content = content,
                        contactName = contacts[userName]?.name,
                        avatarMd5 = contacts[userName]?.avatarMd5,
                    )
                    if (!MomentProjection.matchesKind(moment, kindFilter)) continue
                    results += moment
                    if (results.size == limit) break
                }
                if (kindFilter == null || rows.size < pageSize) break
                cursorTid = rows.last().first
            }
            results
        }
    }

    /** 朋友圈作者聚合：发布数 + 最近发布时间（用于作者筛选）。 */
    fun momentAuthors(wxid: String): List<MomentAuthorDto> {
        val db = replicaStore.openRead(wxid, "db_storage/sns/sns.db") ?: return emptyList()
        val contacts = ReplicaReadContext(replicaStore, wxid).contactMap
        return db.use { conn ->
            conn.query(
                """SELECT user_name, COUNT(*) AS cnt, MAX(tid) AS latest
                   FROM SnsTimeLine GROUP BY user_name"""
            ).mapNotNull { row ->
                val username = row["user_name"] as? String ?: return@mapNotNull null
                val latest = (row["latest"] as? Number)?.toLong() ?: 0L
                MomentAuthorDto(
                    username = username,
                    displayName = contacts[username]?.name ?: username,
                    avatarMd5 = contacts[username]?.avatarMd5,
                    postCount = (row["cnt"] as? Number)?.toInt() ?: 0,
                    latestTime = (latest ushr 23) / 1000,
                )
            }.sortedByDescending { it.latestTime }
        }
    }
}
