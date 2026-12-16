package com.wechatsync.server.web

import com.github.luben.zstd.ZstdInputStream
import com.wechatsync.server.db.ReplicaHandle
import com.wechatsync.server.db.ReplicaSchema
import com.wechatsync.server.db.ReplicaStore
import com.wechatsync.server.storage.StorageLayout
import java.io.ByteArrayInputStream
import java.nio.file.Files
import java.nio.file.Path
import java.util.Locale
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
data class MessageDto(
    val localId: Long,
    val serverId: Long?,
    val localType: Int,
    /** 用户可见类型：text/image/voice/video/emoji/location/card/link/file/quote/transfer/redpacket/miniprogram/channels/chatrecord/system/other。 */
    val kind: String = "text",
    val createTime: Long,
    val sortSeq: Long,
    val isSend: Boolean,
    val sender: String?,
    val senderDisplayName: String? = null,
    val content: String?,
    val imageMd5: String?,
    val videoMd5: String?,
    val voiceSeconds: Int? = null,
    val locationName: String? = null,
    val locationLat: Double? = null,
    val locationLng: Double? = null,
    val cardNickname: String? = null,
    val cardUsername: String? = null,
    val linkTitle: String? = null,
    val linkDesc: String? = null,
    val linkUrl: String? = null,
    val payAmount: String? = null,
    val payStatus: String? = null,
    val redPacketGreeting: String? = null,
    val redPacketLabel: String? = null,
    val appName: String? = null,
    val appIconUrl: String? = null,
    val appThumbMd5: String? = null,
    val appThumbUrl: String? = null,
    val appType: Int? = null,
    val linkSource: String? = null,
    val systemText: String? = null,
    val fileSize: Long? = null,
    val fileExt: String? = null,
    val fileSource: String? = null,
    val finderNickname: String? = null,
    val finderDesc: String? = null,
    val finderCoverUrl: String? = null,
    val finderAvatar: String? = null,
    val finderDuration: Int? = null,
    val quoteSender: String? = null,
    val quoteText: String? = null,
    val sessionUsername: String? = null,
    val sessionDisplayName: String? = null,
    val isRevoke: Boolean,
    val revokeOfServerId: Long?,
    val revokeOriginal: String?,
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
        val contactMap = contactMeta(wxid)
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

    private data class ContactMeta(val name: String, val category: String?, val avatarMd5: String?)

    /** 联系人显示名 + 公众号分类（biz_info.type：1=服务号，其余=订阅号）+ 头像 md5。 */
    private fun contactMeta(wxid: String): Map<String, ContactMeta> {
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
                    val u = row["username"] as? String ?: return@mapNotNull null
                    val bizType = (row["biz_type"] as? Number)?.toInt()
                    val category = when {
                        bizType == null -> null
                        bizType == 1 -> "service"
                        else -> "subscription"
                    }
                    u to ContactMeta(
                        row["name"] as? String ?: u,
                        category,
                        (row["avatar_md5"] as? String)?.takeIf { it.isNotBlank() },
                    )
                }.toMap()
            }.getOrDefault(emptyMap())
        }
    }

    private fun holderName(username: String): String? = when (username) {
        "brandsessionholder" -> "订阅号"
        "brandservicesessionholder" -> "服务号"
        else -> null
    }

    // ---- 消息(跨库聚合) ----

    /**
     * @param revokeMode `marker`(默认,客户端原样:原文已删,只显示标记行) /
     *                   `original`(从归档表取原文并关联) / `hide`(隐藏撤回标记)
     */
    fun messages(
        wxid: String,
        session: String,
        before: Long?,
        limit: Int,
        revokeMode: String = "marker",
    ): MessagePage {
        val table = "Msg_${md5Hex(session)}"
        val myRowId = myRowId(wxid)
        val contactMap = contactMeta(wxid)
        val perDb = mutableListOf<List<MessageDto>>()
        val revokeRefs = mutableListOf<Pair<MessageDto, Long>>()

        // 表名按 md5 分片落入唯一一个 message_*.db：索引命中即直取，未命中再回退全库探测
        val indexedDb = replicaStore.messageDbForTable(wxid, table)
        val candidates = if (indexedDb != null) listOf(indexedDb) else replicaStore.listMessageDbs(wxid)

        for (dbPath in candidates) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(table)) return@use
                val sql = buildString {
                    append("SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, ")
                    append("message_content, WCDB_CT_message_content FROM ")
                    append(quote(table))
                    append(" WHERE ")
                    if (before != null) append("COALESCE(sort_seq, create_time * 1000) < ?") else append("1=1")
                    append(" ORDER BY COALESCE(sort_seq, create_time * 1000) DESC LIMIT ?")
                }
                val params = if (before != null) listOf(before, limit) else listOf(limit)
                val dbRows = runCatching {
                    c.query(sql, params).mapNotNull { row -> rowToMessage(row, myRowId, table, c, contactMap) }
                }.onFailure { e -> log.warn("消息查询失败 {}: {}", table, e.message) }.getOrDefault(emptyList())
                for (dto in dbRows) {
                    if (dto.isRevoke && dto.revokeOfServerId != null) revokeRefs += dto to dto.revokeOfServerId
                }
                perDb += dbRows.filter { revokeMode != "hide" || !it.isRevoke }
            }
        }

        val page = kWayMerge(perDb, limit)
        val nextBefore = page.lastOrNull()?.sortSeq
        if (revokeMode != "original" || revokeRefs.isEmpty()) {
            return MessagePage(page.map { if (it.isRevoke) it.copy(revokeOriginal = null) else it }, nextBefore)
        }

        // 原文关联:归档表按 server_id 取撤回前原文
        val originals = HashMap<Long, String>()
        val ids = revokeRefs.map { it.second }.distinct()
        for (dbPath in replicaStore.listMessageDbs(wxid)) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                val archive = ReplicaSchema.archiveTable(table)
                if (!c.hasTable(archive)) return@use
                runCatching {
                    val placeholders = ids.joinToString(",") { "?" }
                    c.query(
                        "SELECT server_id, local_type, message_content, WCDB_CT_message_content " +
                            "FROM ${quote(archive)} WHERE server_id IN ($placeholders)",
                        ids,
                    ).forEach { row ->
                        val sid = (row["server_id"] as? Number)?.toLong() ?: return@forEach
                        originals[sid] = renderOriginal(
                            (row["local_type"] as? Number)?.toInt() ?: 0,
                            decodeContent(row["message_content"], row["WCDB_CT_message_content"]),
                        )
                    }
                }
            }
        }
        return MessagePage(
            page.map { msg ->
                if (msg.isRevoke && msg.revokeOfServerId != null) {
                    msg.copy(revokeOriginal = originals[msg.revokeOfServerId])
                } else {
                    msg
                }
            },
            nextBefore,
        )
    }

    private fun rowToMessage(
        row: Map<String, Any?>,
        myRowId: Long?,
        table: String,
        conn: ReplicaHandle,
        contactMap: Map<String, ContactMeta>,
    ): MessageDto? {
        val localType = (row["local_type"] as? Number)?.toInt() ?: 0
        val rawContent = decodeContent(row["message_content"], row["WCDB_CT_message_content"])
        val createTime = (row["create_time"] as? Number)?.toLong() ?: 0L
        val sortSeq = (row["sort_seq"] as? Number)?.toLong()?.takeIf { it > 0 } ?: (createTime * 1000)
        val senderRowId = (row["real_sender_id"] as? Number)?.toLong()
        val sender = senderRowId?.let { userNameById(conn, it) }
        val isSend = senderRowId != null && senderRowId == myRowId
        // 微信 4.x 群消息正文带 "发送者:\n" 前缀；剥离后才是用户可见内容
        val content = stripSenderPrefix(rawContent, sender)
        val senderDisplayName = sender?.let { contactMap[it]?.name } ?: sender

        val isRevoke = (localType == 10000 || localType == 10002) &&
            content != null && XmlParse.isRevokeMessage(content)
        val revokeServerId = if (isRevoke && content != null) XmlParse.revokeServerId(content) else null
        val xml = content ?: ""
        val quote = if (localType == 49) XmlParse.messageQuote(xml) else null
        val appType = if (localType == 49) XmlParse.appType(xml) else null
        val kind = when (localType) {
            1 -> "text"
            3 -> "image"
            34 -> "voice"
            42 -> "card"
            43 -> "video"
            47 -> "emoji"
            48 -> "location"
            49 -> when {
                quote != null -> "quote"
                appType == 6 -> "file"
                appType == 42 -> "card"
                appType == 19 -> "chatrecord"
                appType == 33 || appType == 36 -> "miniprogram"
                appType == 51 -> "channels"
                appType == 53 -> "solitaire"
                appType == 50 -> "channelslive"
                appType == 62 -> "pat"
                appType == 8 -> "sticker"
                appType == 2000 -> "transfer"
                appType == 2001 -> "redpacket"
                else -> "link"
            }
            50 -> "voip"
            10000, 10002 -> "system"
            else -> "other"
        }
        val location = if (localType == 48) XmlParse.messageLocation(xml) else null
        val card = if (kind == "card") XmlParse.messageCard(xml) else null
        val transfer = if (kind == "transfer") XmlParse.transferInfo(xml) else null
        val redPacket = if (kind == "redpacket") XmlParse.redPacketInfo(xml) else null
        val miniProgram = if (kind == "miniprogram") XmlParse.miniProgramInfo(xml) else null
        val file = if (kind == "file") XmlParse.fileInfo(xml) else null
        val link = if (kind == "link") XmlParse.linkInfo(xml) else null
        val stickerThumb = if (kind == "sticker") XmlParse.appThumb(xml) else null
        val channelsLive = if (kind == "channelslive") XmlParse.channelsLiveInfo(xml) else null
        val channels = if (kind == "channels") XmlParse.channelsInfo(xml) else null
        val chatRecord = if (kind == "chatrecord") XmlParse.chatRecordInfo(xml) else null
        val systemText = when (kind) {
            "system", "voip" -> XmlParse.systemText(xml)
            "pat" -> XmlParse.text(xml, "title") ?: XmlParse.systemText(xml)
            else -> null
        }

        return MessageDto(
            localId = (row["local_id"] as? Number)?.toLong() ?: 0L,
            serverId = (row["server_id"] as? Number)?.toLong(),
            localType = localType,
            kind = kind,
            createTime = createTime,
            sortSeq = sortSeq,
            isSend = isSend,
            sender = sender,
            senderDisplayName = senderDisplayName,
            content = content,
            imageMd5 = if (localType == 3) XmlParse.md5(xml) else null,
            videoMd5 = if (localType == 43) XmlParse.md5(xml) else null,
            voiceSeconds = if (localType == 34) XmlParse.voiceSeconds(xml) else null,
            locationName = location?.name,
            locationLat = location?.latitude,
            locationLng = location?.longitude,
            cardNickname = card?.nickname,
            cardUsername = card?.username,
            linkTitle = when (kind) {
                "file" -> file?.title ?: XmlParse.text(xml, "title")
                "link" -> link?.title ?: XmlParse.text(xml, "title")
                "solitaire", "channelslive" -> XmlParse.text(xml, "title")
                "quote", "miniprogram", "chatrecord" -> XmlParse.text(xml, "title")
                else -> null
            },
            linkDesc = when (kind) {
                "link" -> link?.desc
                "file" -> XmlParse.text(xml, "des") ?: XmlParse.text(xml, "description")
                "chatrecord" -> chatRecord?.desc
                else -> null
            },
            linkUrl = if (kind == "link") link?.url else null,
            linkSource = if (kind == "link") link?.source else null,
            payAmount = transfer?.amount,
            payStatus = transfer?.status,
            redPacketGreeting = redPacket?.greeting,
            redPacketLabel = redPacket?.label,
            appName = miniProgram?.appName,
            appIconUrl = miniProgram?.iconUrl,
            appThumbMd5 = miniProgram?.thumbMd5 ?: link?.thumbMd5 ?: stickerThumb?.md5,
            appThumbUrl = miniProgram?.thumbUrl ?: link?.thumbUrl ?: stickerThumb?.url,
            appType = appType,
            systemText = systemText,
            fileSize = file?.size,
            fileExt = file?.ext,
            fileSource = file?.source,
            finderNickname = channels?.nickname ?: channelsLive?.nickname,
            finderDesc = channels?.desc,
            finderCoverUrl = channels?.coverUrl,
            finderAvatar = channels?.avatar ?: channelsLive?.avatar,
            finderDuration = channels?.duration,
            quoteSender = quote?.sender,
            quoteText = quote?.text,
            isRevoke = isRevoke,
            revokeOfServerId = revokeServerId,
            revokeOriginal = null,
        )
    }

    /** k 路归并:输入为各库有序(降序)列表,合并取前 limit 条 */
    private fun kWayMerge(lists: List<List<MessageDto>>, limit: Int): List<MessageDto> {
        val result = ArrayList<MessageDto>(minOf(limit, lists.size))
        val cursor = IntArray(lists.size)
        while (result.size < limit) {
            var best = -1
            var bestSeq = Long.MIN_VALUE
            for (i in lists.indices) {
                val idx = cursor[i]
                if (idx >= lists[i].size) continue
                val seq = lists[i][idx].sortSeq
                if (seq > bestSeq) {
                    bestSeq = seq
                    best = i
                }
            }
            if (best < 0) break
            result.add(lists[best][cursor[best]])
            cursor[best]++
        }
        return result
    }

    private val senderPrefix = Regex("""^([^:\n]{1,64}):\n""")

    /** 群消息前缀 `发送者:\n` 剥离；前缀与发送者不一致时保留原文。 */
    private fun stripSenderPrefix(content: String?, sender: String?): String? {
        if (content == null) return null
        val match = senderPrefix.find(content) ?: return content
        val prefix = match.groupValues[1]
        if (sender != null && prefix != sender) return content
        return content.substring(match.range.last + 1).ifEmpty { content }
    }

    private fun renderOriginal(localType: Int, content: String?): String {
        if (content.isNullOrBlank()) return "[内容已清理]"
        return when (localType) {
            3 -> "[图片]"
            34 -> "[语音]"
            43 -> "[视频]"
            49 -> XmlParse.linkTitle(content) ?: "[链接]"
            else -> {
                val text = XmlParse.value(content, "replacemsg") ?: content
                text.take(500)
            }
        }
    }

    /**
     * 解压 WCDB 列级压缩:
     * `WCDB_CT_* = (compressedType << 1) | (isBlob ? 1 : 0)`;
     * compressedType 0=未压缩、2=ZSTDNormal;1=ZSTDDict(暂不支持,返回 null)。
     */
    private fun decodeContent(value: Any?, ctValue: Any?): String? {
        val bytes = when (value) {
            null -> return null
            is ByteArray -> value
            is String -> return value
            else -> return value.toString()
        }
        val ct = (ctValue as? Number)?.toInt() ?: 0
        if (ct == 0) return bytes.toString(Charsets.UTF_8)
        val compressedType = ct shr 1
        if (compressedType != 2) return null
        return runCatching {
            ZstdInputStream(ByteArrayInputStream(bytes)).use { it.readBytes().toString(Charsets.UTF_8) }
        }.onFailure { e -> log.warn("zstd 解压失败: {}", e.message) }.getOrNull()
    }

    private fun userNameById(conn: ReplicaHandle, rowId: Long): String? =
        runCatching {
            conn.queryOne("SELECT user_name FROM Name2Id WHERE rowid = ?", listOf(rowId))?.get("user_name") as? String
        }.getOrNull()

    /** 我的 wxid 在消息库 Name2Id 中的 rowid(判断 isSend) */
    private fun myRowId(wxid: String): Long? {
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

    // ---- 搜索(FTS5 MATCH) ----

    private data class FtsHit(
        val rowId: Long,
        val sessionId: Long,
        val sortSeq: Long,
        val messageLocalId: Long,
    )

    /**
     * 全文搜索:读取服务器重建的 `message_fts.db`,按 `message_fts_v4_*` MATCH,
     * JOIN `_aux_*` 取 session/sort_seq/local_id,再回消息库取详情。
     */
    fun search(
        wxid: String,
        q: String,
        session: String?,
        before: Long?,
        limit: Int,
        includeRevoked: Boolean,
        kind: String? = null,
        sender: String? = null,
        from: Long? = null,
        to: Long? = null,
    ): MessagePage {
        if (q.isBlank()) return MessagePage(emptyList(), null)
        val match = escapeFtsQuery(q) ?: return MessagePage(emptyList(), null)
        val fts = replicaStore.openRead(wxid, "db_storage/message/message_fts.db")
            ?: return MessagePage(emptyList(), null)

        return fts.use { fdb ->
            val sessionRowId = session?.takeIf { it.isNotBlank() }?.let {
                (fdb.queryOne("SELECT rowid AS rid FROM name2id WHERE username = ? LIMIT 1", listOf(it))
                    ?.get("rid") as? Number)?.toLong()
            }
            // _range：会话索引批次范围；end_local_id 为该会话已索引的最大 local_id
            val maxIndexed = if (sessionRowId != null) {
                runCatching {
                    (fdb.queryOne(
                        "SELECT COALESCE(MAX(end_local_id),0) AS m FROM ${ReplicaSchema.FTS_RANGE_TABLE} WHERE session_id = ?",
                        listOf(sessionRowId),
                    )?.get("m") as? Number)?.toLong() ?: 0L
                }.getOrDefault(0L)
            } else {
                0L
            }

            // 过滤必须发生在 MATCH 的结果集上再分页；先取一页再在程序里筛，会少消息、
            // 页数也会乱。v4 虚表列：message_local_id / sort_seq / local_type /
            // session_id / sender_id / create_time（秒），全部可直接用于 WHERE。
            val kindTypes = localTypesForKind(kind)
            val needsPostFilter = kind?.lowercase() in setOf(
                "card", "file", "link", "quote", "transfer", "redpacket", "miniprogram", "channels", "chatrecord",
                "solitaire", "channelslive", "pat", "sticker",
            )
            val senderRowId = sender?.takeIf { it.isNotBlank() }?.let { name ->
                (fdb.queryOne("SELECT rowid AS rid FROM name2id WHERE username = ? LIMIT 1", listOf(name))
                    ?.get("rid") as? Number)?.toLong()
            }
            // 指定的发送者在 name2id 里不存在 → 不可能有命中
            if (!sender.isNullOrBlank() && senderRowId == null) {
                return@use MessagePage(emptyList(), null)
            }
            // 49 系（文件/卡片/链接/引用）在索引里同属 local_type=49，细分只能在回查后做，
            // 因此放宽取数再裁剪；其余类型都已下推，按 limit 取即可
            val fetchLimit = if (needsPostFilter) limit * 4 else limit

            val hits = ArrayList<FtsHit>()
            for (shard in 0 until ReplicaSchema.FTS_SHARD_COUNT) {
                val table = ReplicaSchema.ftsTable(shard)
                val aux = ReplicaSchema.ftsAuxTable(shard)
                if (!fdb.hasTable(table) || !fdb.hasTable(aux)) continue
                val sql = buildString {
                    append("SELECT s.rowid AS rid, a.session_id AS sid, a.sort_seq AS seq, a.message_local_id AS mlid ")
                    append("FROM ${quote(table)} s JOIN ${quote(aux)} a ON a.rowid = s.rowid ")
                    append("WHERE ${quote(table)} MATCH ?")
                    if (sessionRowId != null) append(" AND a.session_id = ?")
                    if (before != null) append(" AND a.sort_seq < ?")
                    // _range 只覆盖已索引区间；越界命中在回查时会落空，提前裁掉
                    if (maxIndexed > 0) append(" AND a.message_local_id <= ?")
                    // 时间范围用 create_time（秒）而非 sort_seq：两者实测可差数十秒
                    if (from != null) append(" AND s.create_time >= ?")
                    if (to != null) append(" AND s.create_time <= ?")
                    if (senderRowId != null) append(" AND s.sender_id = ?")
                    if (kindTypes != null) {
                        // 只比低 16 位：索引里存的是建索引那一刻的 local_type，可能带高位标志
                        append(" AND (s.local_type & 65535) IN (").append(kindTypes.joinToString(",")).append(")")
                    }
                    // 排序保持时间倒序：会话内搜索在微信原生里就是"最近优先"，
                    // 且分页游标就是 sort_seq——改成 bm25 排序会让 before 游标失效。
                    append(" ORDER BY a.sort_seq DESC LIMIT ?")
                }
                val params = mutableListOf<Any?>(match)
                if (sessionRowId != null) params += sessionRowId
                if (before != null) params += before
                if (maxIndexed > 0) params += maxIndexed
                if (from != null) params += from
                if (to != null) params += to
                if (senderRowId != null) params += senderRowId
                params += fetchLimit
                runCatching { fdb.query(sql, params) }
                    .onFailure { e -> log.warn("搜索分片失败 {}: {}", table, e.message) }
                    .getOrDefault(emptyList())
                    .forEach { row ->
                        val rid = (row["rid"] as? Number)?.toLong() ?: return@forEach
                        val sid = (row["sid"] as? Number)?.toLong() ?: return@forEach
                        val seq = (row["seq"] as? Number)?.toLong() ?: 0L
                        val mlid = (row["mlid"] as? Number)?.toLong() ?: return@forEach
                        hits += FtsHit(rid, sid, seq, mlid)
                    }
            }

            val top = hits.sortedByDescending { it.sortSeq }.take(fetchLimit)
            val sessionNames = HashMap<Long, String>()
            val sids = top.map { it.sessionId }.distinct()
            if (sids.isNotEmpty()) {
                val placeholders = sids.joinToString(",") { "?" }
                runCatching {
                    fdb.query(
                        "SELECT rowid AS rid, username FROM name2id WHERE rowid IN ($placeholders)",
                        sids,
                    ).forEach { row ->
                        val sid = (row["rid"] as? Number)?.toLong() ?: return@forEach
                        (row["username"] as? String)?.let { sessionNames[sid] = it }
                    }
                }
            }

            val myRowId = myRowId(wxid)
            val contacts = contactMeta(wxid)
            val messages = ArrayList<MessageDto>(top.size)
            for (hit in top) {
                if (messages.size >= limit) break
                val username = sessionNames[hit.sessionId] ?: continue
                val msg = findMessageByLocalId(wxid, username, hit.messageLocalId, myRowId, includeRevoked, contacts) ?: continue
                // 49 系细分（文件/卡片/链接/引用）只能回查后判断；其余类型已在 SQL 里过滤
                if (needsPostFilter && msg.kind != kind?.lowercase()) continue
                messages += msg.copy(
                    sessionUsername = username,
                    sessionDisplayName = contacts[username]?.name ?: username,
                )
            }
            val enriched = if (includeRevoked && !session.isNullOrBlank()) {
                attachRevokeOriginals(wxid, session, messages)
            } else {
                messages
            }
            MessagePage(enriched, enriched.lastOrNull()?.sortSeq)
        }
    }

    private fun findMessageByLocalId(
        wxid: String,
        sessionUsername: String,
        localId: Long,
        myRowId: Long?,
        includeRevoked: Boolean,
        contactMap: Map<String, ContactMeta> = contactMeta(wxid),
    ): MessageDto? {
        val table = "Msg_${md5Hex(sessionUsername)}"
        val indexedDb = replicaStore.messageDbForTable(wxid, table)
        val candidates = if (indexedDb != null) listOf(indexedDb) else replicaStore.listMessageDbs(wxid)
        for (dbPath in candidates) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(table)) return@use
                val row = runCatching {
                    c.queryOne(
                        "SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, " +
                            "message_content, WCDB_CT_message_content FROM ${quote(table)} WHERE local_id = ? LIMIT 1",
                        listOf(localId),
                    )
                }.getOrNull()
                if (row != null) return rowToMessage(row, myRowId, table, c, contactMap)
            }
        }
        if (!includeRevoked) return null
        val archive = ReplicaSchema.archiveTable(table)
        for (dbPath in candidates) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(archive)) return@use
                val row = runCatching {
                    c.queryOne(
                        "SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, " +
                            "message_content, WCDB_CT_message_content FROM ${quote(archive)} WHERE local_id = ? LIMIT 1",
                        listOf(localId),
                    )
                }.getOrNull()
                if (row != null) return rowToMessage(row, myRowId, table, c, contactMap)
            }
        }
        return null
    }

    /** 为撤回标记行补充归档表原文（与 messages 的 original 模式一致）。 */
    private fun attachRevokeOriginals(
        wxid: String,
        sessionUsername: String,
        messages: List<MessageDto>,
    ): List<MessageDto> {
        val refs = messages.filter { it.isRevoke && it.revokeOfServerId != null }
        if (refs.isEmpty()) return messages
        val ids = refs.mapNotNull { it.revokeOfServerId }.distinct()
        if (ids.isEmpty()) return messages
        val originals = HashMap<Long, String>()
        val placeholders = ids.joinToString(",") { "?" }
        val table = "Msg_${md5Hex(sessionUsername)}"
        val archive = ReplicaSchema.archiveTable(table)
        for (dbPath in replicaStore.listMessageDbs(wxid)) {
            val conn = replicaStore.openReadPath(wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(archive)) return@use
                runCatching {
                    c.query(
                        "SELECT server_id, local_type, message_content, WCDB_CT_message_content " +
                            "FROM ${quote(archive)} WHERE server_id IN ($placeholders)",
                        ids,
                    ).forEach { row ->
                        val sid = (row["server_id"] as? Number)?.toLong() ?: return@forEach
                        originals[sid] = renderOriginal(
                            (row["local_type"] as? Number)?.toInt() ?: 0,
                            decodeContent(row["message_content"], row["WCDB_CT_message_content"]),
                        )
                    }
                }
            }
        }
        return messages.map { msg ->
            if (msg.isRevoke && msg.revokeOfServerId != null) {
                msg.copy(revokeOriginal = originals[msg.revokeOfServerId])
            } else {
                msg
            }
        }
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
        val contacts = contactMeta(wxid)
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
        val contacts = contactMeta(wxid)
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
