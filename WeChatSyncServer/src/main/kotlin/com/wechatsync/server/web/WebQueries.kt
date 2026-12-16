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
 * 网页端数据查询:全部读取服务器端的加密重建库(SQLCipher,dbKey 同微信库)。
 * 消息表跨 message_*.db.sqlite 聚合,按 sort_seq 全局排序分页;
 * 压缩列(`WCDB_CT_* != 0`)在读取时用 zstd 解压。
 */
class WebQueries(private val layout: StorageLayout, private val replicaStore: ReplicaStore) {
    private val log = org.slf4j.LoggerFactory.getLogger("WebQueries")
    private val keyReader = KeyReader(layout)
    private val nicknameRegex = Regex("<nickname>([^<]*)</nickname>")

    fun accounts(): List<AccountInfo> {
        val dir = layout.accountsDir
        if (!Files.isDirectory(dir)) return emptyList()
        return runCatching {
            Files.list(dir).use { s ->
                s.filter { Files.isDirectory(it) }
                    .map { it.fileName.toString() }
                    .sorted()
                    .map { wxid ->
                        val self = accountSelf(wxid)
                        AccountInfo(
                            wxid = wxid,
                            hasKeys = Files.isDirectory(layout.keysDir(wxid)) &&
                                Files.list(layout.keysDir(wxid)).use { st -> st.findAny().isPresent },
                            sessionCount = runCatching { sessions(wxid).size }.getOrDefault(0),
                            nickname = self.first,
                            avatarMd5 = self.second,
                        )
                    }.toList()
            }
        }.getOrDefault(emptyList())
    }

    /** 账号自身的昵称与头像 md5（contact 表中 username = wxid 的 self 行）。 */
    private fun accountSelf(wxid: String): Pair<String?, String?> {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db") ?: return null to null
        return db.use { conn ->
            runCatching {
                val row = conn.queryOne(
                    "SELECT nick_name, head_img_md5 FROM contact WHERE username = ? LIMIT 1",
                    listOf(wxid),
                )
                ((row?.get("nick_name") as? String)?.takeIf { it.isNotBlank() }) to
                    ((row?.get("head_img_md5") as? String)?.takeIf { it.isNotBlank() })
            }.getOrDefault(null to null)
        }
    }

    /** 当前账号自身资料（contact 表中 username = wxid 的 self 行）。 */
    fun profile(wxid: String): ProfileDto {
        val db = replicaStore.openRead(wxid, "db_storage/contact/contact.db")
        val row = db?.use { conn ->
            runCatching {
                conn.queryOne(
                    "SELECT nick_name, alias, description, head_img_md5 FROM contact WHERE username = ? LIMIT 1",
                    listOf(wxid),
                )
            }.getOrNull()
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
            runCatching {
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
            }.getOrDefault(emptyList())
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
            runCatching {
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
            }.onFailure { e -> log.warn("联系人查询失败: {}", e.message) }.getOrDefault(emptyList())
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
            runCatching {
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
                val filtered = !kind.isNullOrBlank() || from != null || to != null
                val fetchLimit = if (filtered) limit * 5 else limit

                val sql = if (hasArchive) {
                    buildString {
                        append("SELECT tid, user_name, content FROM (")
                        append("SELECT tid, user_name, content FROM \"SnsTimeLine\"")
                        if (where.isNotEmpty()) append(" WHERE ").append(where.joinToString(" AND "))
                        append(" UNION ALL ")
                        append("SELECT a.tid, a.user_name, a.content FROM \"${ReplicaSchema.SNS_ARCHIVE_TABLE}\" a")
                        append(" WHERE NOT EXISTS (SELECT 1 FROM \"SnsTimeLine\" m WHERE m.tid = a.tid)")
                        if (where.isNotEmpty()) append(" AND ").append(where.joinToString(" AND "))
                        append(") ORDER BY tid DESC LIMIT ?")
                    }
                } else {
                    buildString {
                        append("SELECT tid, user_name, content FROM \"SnsTimeLine\"")
                        if (where.isNotEmpty()) append(" WHERE ").append(where.joinToString(" AND "))
                        append(" ORDER BY tid DESC LIMIT ?")
                    }
                }
                val params = if (hasArchive) whereParams + whereParams + fetchLimit else whereParams + fetchLimit
                conn.query(sql, params).mapNotNull { row ->
                    val content = row["content"] as? String
                    val tid = (row["tid"] as? Number)?.toLong() ?: 0L
                    val userName = row["user_name"] as? String ?: ""
                    val contactName = contacts[userName]?.name?.takeIf { it != userName }
                    val xmlNickname = content?.let { nicknameRegex.find(it)?.groupValues?.get(1) }
                        ?.takeIf { it.isNotBlank() }
                    MomentDto(
                        tid = tid,
                        createTime = (tid ushr 23) / 1000,
                        userName = userName,
                        nickname = contactName ?: xmlNickname,
                        avatarMd5 = contacts[userName]?.avatarMd5,
                        text = content?.let { XmlParse.momentText(it) },
                        urls = content?.let { XmlParse.momentUrls(it) } ?: emptyList(),
                        media = content?.let { xml ->
                            XmlParse.momentMedia(xml).map { MomentMediaDto(it.url, it.thumb, it.key, it.token, it.kind) }
                        } ?: emptyList(),
                        likes = content?.let { xml ->
                            XmlParse.momentLikes(xml).map { MomentLikeDto(it.nickname, it.userName) }
                        } ?: emptyList(),
                        comments = content?.let { xml ->
                            XmlParse.momentComments(xml).map {
                                MomentCommentDto(it.id, it.nickname, it.userName, it.content, it.createTime, it.refCommentId, it.refNickname)
                            }
                        } ?: emptyList(),
                        location = content?.let { xml ->
                            XmlParse.momentLocation(xml)?.let { info -> MomentLocationDto(info.name, info.latitude, info.longitude) }
                        },
                    )
                }.filter { moment ->
                    (kind.isNullOrBlank() || kind == "all" || momentMatchesKind(moment, kind)) &&
                        (from == null || moment.createTime >= from) &&
                        (to == null || moment.createTime <= to)
                }.take(limit)
            }.getOrDefault(emptyList())
        }
    }

    /** 朋友圈作者聚合：发布数 + 最近发布时间（用于作者筛选）。 */
    fun momentAuthors(wxid: String): List<MomentAuthorDto> {
        val db = replicaStore.openRead(wxid, "db_storage/sns/sns.db") ?: return emptyList()
        val contacts = ReplicaReadContext(replicaStore, wxid).contactMap
        return db.use { conn ->
            runCatching {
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
            }.getOrDefault(emptyList())
        }
    }

    private fun momentMatchesKind(moment: MomentDto, kind: String): Boolean = when (kind) {
        "image" -> moment.media.any { it.kind == "image" }
        "video" -> moment.media.any { it.kind == "video" }
        "location" -> moment.location != null
        "text" -> moment.media.isEmpty() && moment.location == null && !moment.text.isNullOrBlank()
        else -> true
    }

    // ---- 基础设施 ----

    private fun quote(identifier: String): String =
        "\"" + identifier.replace("\"", "\"\"") + "\""

    /**
     * 把用户输入转成 FTS5 MATCH 表达式。
     *
     * 原始输入直接进 `MATCH ?` 时，`-`、`*`、`"`、`(`、`AND`/`NEAR` 等会被当成查询语法，
     * 轻则语义漂移（`a-b` 变成"含 a 不含 b"），重则 prepare 失败——而调用方 `runCatching`
     * 把异常吞成"没有结果"，用户看到的是搜索失灵。
     *
     * 处理：按空白切词，每个词用双引号包裹（内部引号翻倍）后以隐式 AND 连接。
     * 双引号在 FTS5 里是 phrase，对 MMFtsTokenizer（CJK 逐字分词）等价于"这些字相邻"，
     * 与微信原生搜索的语义一致。
     */
    /**
     * kind → 索引里的 local_type 集合。返回 null 表示不按类型过滤。
     * `card` / `file` / `link` / `quote` 在微信里同属 local_type=49，只能回查后细分。
     */
    private fun localTypesForKind(kind: String?): List<Int>? = when (kind?.lowercase()) {
        null, "", "all" -> null
        "text" -> listOf(1)
        "image" -> listOf(3)
        "voice" -> listOf(34)
        "video" -> listOf(43)
        "card", "file", "link", "quote", "transfer", "redpacket", "miniprogram", "channels", "chatrecord",
        "solitaire", "channelslive", "pat", "sticker" -> listOf(49)
        "emoji" -> listOf(47)
        "location" -> listOf(48)
        "voip" -> listOf(50)
        "system" -> listOf(10000, 10002)
        else -> null
    }

    private fun escapeFtsQuery(raw: String): String? {
        val tokens = raw.trim().take(200).split(WHITESPACE).filter { it.isNotBlank() }
        if (tokens.isEmpty()) return null
        return tokens.joinToString(" ") { "\"" + it.replace("\"", "\"\"") + "\"" }
    }

    private companion object {
        private val WHITESPACE = Regex("""\s+""")
    }

    /** wxid_xxx_203d → wxid_xxx(去掉 4 位随机后缀) */
    private fun cleanWxid(accountId: String): String? {
        val m = Regex("""^(wxid_[0-9a-zA-Z]+?)_[0-9a-zA-Z]{4}$""").find(accountId)
        return m?.groupValues?.get(1) ?: accountId
    }

    private fun md5Hex(input: String): String {
        val md = java.security.MessageDigest.getInstance("MD5")
        return md.digest(input.toByteArray()).joinToString("") { "%02x".format(it) }
    }
}
