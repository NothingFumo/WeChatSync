package com.wechatsync.server.web

import com.github.luben.zstd.ZstdInputStream
import com.wechatsync.server.db.ReplicaHandle
import com.wechatsync.server.db.ReplicaSchema
import com.wechatsync.server.db.ReplicaStore
import java.io.ByteArrayInputStream
import org.slf4j.LoggerFactory

internal data class MessageQuery(
    val session: String? = null,
    val before: Long? = null,
    val limit: Int = 50,
    val revokeMode: String = "marker",
    val q: String? = null,
    val includeRevoked: Boolean = false,
    val kind: String? = null,
    val sender: String? = null,
    val from: Long? = null,
    val to: Long? = null,
)

/**
 * 服务端消息读取 module：分页与 FTS 搜索共享一个 interface，
 * 内部统一候选分片定位、行转换、撤回原文关联与请求级读上下文。
 */
internal class MessageReader(private val replicaStore: ReplicaStore) {
    private val log = LoggerFactory.getLogger("MessageReader")

    fun page(wxid: String, query: MessageQuery): MessagePage {
        val ctx = ReplicaReadContext(replicaStore, wxid)
        return if (query.q.isNullOrBlank()) readMessages(ctx, query) else readSearch(ctx, query)
    }

    private fun readMessages(ctx: ReplicaReadContext, query: MessageQuery): MessagePage {
        val session = query.session?.takeIf { it.isNotBlank() } ?: return MessagePage(emptyList(), null)
        val table = ctx.messageTable(session)
        val sessionDisplayName = ctx.contactMap[session]?.name ?: session
        val perDb = mutableListOf<List<MessageDto>>()

        for (dbPath in ctx.messageCandidates(session)) {
            val conn = replicaStore.openReadPath(ctx.wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(table)) return@use
                val sql = buildString {
                    append("SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, ")
                    append("message_content, WCDB_CT_message_content FROM ")
                    append(quote(table))
                    append(" WHERE ")
                    if (query.before != null) append("COALESCE(sort_seq, create_time * 1000) < ?") else append("1=1")
                    append(" ORDER BY COALESCE(sort_seq, create_time * 1000) DESC LIMIT ?")
                }
                val params = if (query.before != null) listOf(query.before, query.limit) else listOf(query.limit)
                val dbRows = runCatching {
                    c.query(sql, params).mapNotNull { row ->
                        rowToMessage(row, ctx, c, table, session, sessionDisplayName)
                    }
                }.onFailure { e -> log.warn("消息查询失败 {}: {}", table, e.message) }.getOrDefault(emptyList())
                perDb += dbRows.filter { query.revokeMode != "hide" || it !is RevokeMessageDto }
            }
        }

        val page = kWayMerge(perDb, query.limit)
        val nextBefore = page.lastOrNull()?.sortSeq
        val enriched = if (query.revokeMode == "original") attachRevokeOriginals(ctx, page) else page
        return MessagePage(enriched, nextBefore)
    }

    private fun readSearch(ctx: ReplicaReadContext, query: MessageQuery): MessagePage {
        val rawQ = query.q?.takeIf { it.isNotBlank() } ?: return MessagePage(emptyList(), null)
        val match = escapeFtsQuery(rawQ) ?: return MessagePage(emptyList(), null)
        val fts = replicaStore.openRead(ctx.wxid, "db_storage/message/message_fts.db")
            ?: return MessagePage(emptyList(), null)

        return fts.use { fdb ->
            val sessionRowId = query.session?.takeIf { it.isNotBlank() }?.let { username ->
                (fdb.queryOne("SELECT rowid AS rid FROM name2id WHERE username = ? LIMIT 1", listOf(username))
                    ?.get("rid") as? Number)?.toLong()
            }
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
            val normalizedKind = query.kind?.lowercase()
            val kindTypes = localTypesForKind(normalizedKind)
            val needsPostFilter = normalizedKind in setOf(
                "card", "file", "link", "quote", "transfer", "redpacket", "miniprogram", "channels",
                "chatrecord", "solitaire", "channelslive", "pat", "sticker",
            )
            val senderRowId = query.sender?.takeIf { it.isNotBlank() }?.let { name ->
                (fdb.queryOne("SELECT rowid AS rid FROM name2id WHERE username = ? LIMIT 1", listOf(name))
                    ?.get("rid") as? Number)?.toLong()
            }
            if (!query.sender.isNullOrBlank() && senderRowId == null) {
                return@use MessagePage(emptyList(), null)
            }
            val fetchLimit = if (needsPostFilter) query.limit * 4 else query.limit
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
                    if (query.before != null) append(" AND a.sort_seq < ?")
                    if (maxIndexed > 0) append(" AND a.message_local_id <= ?")
                    if (query.from != null) append(" AND s.create_time >= ?")
                    if (query.to != null) append(" AND s.create_time <= ?")
                    if (senderRowId != null) append(" AND s.sender_id = ?")
                    if (kindTypes != null) {
                        append(" AND (s.local_type & 65535) IN (")
                        append(kindTypes.joinToString(","))
                        append(")")
                    }
                    append(" ORDER BY a.sort_seq DESC LIMIT ?")
                }
                val params = mutableListOf<Any?>(match)
                if (sessionRowId != null) params += sessionRowId
                if (query.before != null) params += query.before
                if (maxIndexed > 0) params += maxIndexed
                if (query.from != null) params += query.from
                if (query.to != null) params += query.to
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

            val messages = ArrayList<MessageDto>(top.size)
            for (hit in top) {
                if (messages.size >= query.limit) break
                val username = sessionNames[hit.sessionId] ?: continue
                val displayName = ctx.contactMap[username]?.name ?: username
                val msg = findMessageByLocalId(ctx, username, hit.messageLocalId, query.includeRevoked) ?: continue
                if (needsPostFilter && !matchesKind(msg.kindName(), normalizedKind)) continue
                messages += msg.withSession(username, displayName)
            }
            val enriched = if (query.includeRevoked) attachRevokeOriginals(ctx, messages) else messages
            MessagePage(enriched, enriched.lastOrNull()?.sortSeq)
        }
    }

    private fun findMessageByLocalId(
        ctx: ReplicaReadContext,
        sessionUsername: String,
        localId: Long,
        includeRevoked: Boolean,
    ): MessageDto? {
        val table = ctx.messageTable(sessionUsername)
        val displayName = ctx.contactMap[sessionUsername]?.name ?: sessionUsername
        for (dbPath in ctx.messageCandidates(sessionUsername)) {
            val conn = replicaStore.openReadPath(ctx.wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(table)) return@use
                val row = runCatching {
                    c.queryOne(
                        "SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, " +
                            "message_content, WCDB_CT_message_content FROM ${quote(table)} WHERE local_id = ? LIMIT 1",
                        listOf(localId),
                    )
                }.getOrNull()
                if (row != null) return rowToMessage(row, ctx, c, table, sessionUsername, displayName)
            }
        }
        if (!includeRevoked) return null
        val archive = ReplicaSchema.archiveTable(table)
        for (dbPath in ctx.messageCandidates(sessionUsername)) {
            val conn = replicaStore.openReadPath(ctx.wxid, dbPath) ?: continue
            conn.use { c ->
                if (!c.hasTable(archive)) return@use
                val row = runCatching {
                    c.queryOne(
                        "SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, " +
                            "message_content, WCDB_CT_message_content FROM ${quote(archive)} WHERE local_id = ? LIMIT 1",
                        listOf(localId),
                    )
                }.getOrNull()
                if (row != null) return rowToMessage(row, ctx, c, table, sessionUsername, displayName)
            }
        }
        return null
    }

    private fun attachRevokeOriginals(ctx: ReplicaReadContext, messages: List<MessageDto>): List<MessageDto> {
        val refs = messages.filterIsInstance<RevokeMessageDto>().filter { it.revokeOfServerId != null }
        if (refs.isEmpty()) return messages
        val ids = refs.mapNotNull { it.revokeOfServerId }.distinct()
        if (ids.isEmpty()) return messages
        val originals = HashMap<Long, String>()
        val placeholders = ids.joinToString(",") { "?" }
        val sessions = refs.mapNotNull { it.sessionUsername }.distinct()
        for (sessionUsername in sessions) {
            val table = ctx.messageTable(sessionUsername)
            val archive = ReplicaSchema.archiveTable(table)
            for (dbPath in ctx.messageDbs()) {
                val conn = replicaStore.openReadPath(ctx.wxid, dbPath) ?: continue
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
        }
        return messages.map { msg ->
            if (msg is RevokeMessageDto && msg.revokeOfServerId != null) {
                val original = originals[msg.revokeOfServerId]
                val common = msg.asCommon().copy(content = original ?: msg.content)
                RevokeMessageDto(common, msg.revokeOfServerId, original)
            } else {
                msg
            }
        }
    }

    private fun rowToMessage(
        row: Map<String, Any?>,
        ctx: ReplicaReadContext,
        conn: ReplicaHandle,
        table: String,
        sessionUsername: String,
        sessionDisplayName: String,
    ): MessageDto? {
        val localType = (row["local_type"] as? Number)?.toInt() ?: 0
        val rawContent = decodeContent(row["message_content"], row["WCDB_CT_message_content"])
        val createTime = (row["create_time"] as? Number)?.toLong() ?: 0L
        val sortSeq = (row["sort_seq"] as? Number)?.toLong()?.takeIf { it > 0 } ?: (createTime * 1000)
        val senderRowId = (row["real_sender_id"] as? Number)?.toLong()
        val sender = senderRowId?.let { userNameById(conn, it) }
        val isSend = senderRowId != null && senderRowId == ctx.myRowId
        val baseContent = stripSenderPrefix(rawContent, sender)
        val senderDisplayName = sender?.let { ctx.contactMap[it]?.name } ?: sender
        val common = MessageCommon(
            localId = (row["local_id"] as? Number)?.toLong() ?: 0L,
            serverId = (row["server_id"] as? Number)?.toLong(),
            createTime = createTime,
            sortSeq = sortSeq,
            isSend = isSend,
            sender = sender,
            content = baseContent,
            senderDisplayName = senderDisplayName,
            sessionUsername = sessionUsername,
            sessionDisplayName = sessionDisplayName,
        )
        val xml = baseContent
        val isRevoke = (localType == 10000 || localType == 10002) && XmlParse.isRevokeMessage(xml)
        if (isRevoke) {
            return RevokeMessageDto(
                common.copy(content = "已撤回"),
                XmlParse.revokeServerId(xml),
                revokeOriginal = null,
            )
        }
        val kind = when (localType) {
            1 -> "text"
            3 -> "image"
            34 -> "voice"
            42 -> "card"
            43 -> "video"
            47 -> "emoji"
            48 -> "location"
            49 -> {
                val quote = XmlParse.messageQuote(xml)
                val appType = XmlParse.appType(xml)
                when {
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
            }
            50 -> "voip"
            10000, 10002 -> "system"
            else -> "other"
        }
        return when (kind) {
            "text" -> TextMessageDto(common)
            "image" -> ImageMessageDto(common.copy(content = "[图片]"), imageMd5 = XmlParse.md5(xml))
            "voice" -> {
                val seconds = XmlParse.voiceSeconds(xml)
                VoiceMessageDto(
                    common.copy(content = if (seconds != null) "语音 ${seconds}″" else "语音"),
                    voiceSeconds = seconds,
                )
            }
            "video" -> VideoMessageDto(common.copy(content = "[视频]"), videoMd5 = XmlParse.md5(xml))
            "emoji" -> {
                val content = baseContent.takeIf { it.isNotBlank() && !it.contains("<") } ?: "[表情]"
                EmojiMessageDto(common.copy(content = content))
            }
            "location" -> {
                val location = XmlParse.messageLocation(xml)
                LocationMessageDto(
                    common.copy(content = location?.name ?: baseContent),
                    locationName = location?.name,
                    locationLat = location?.latitude,
                    locationLng = location?.longitude,
                )
            }
            "card" -> {
                val card = XmlParse.messageCard(xml)
                CardMessageDto(
                    common.copy(content = card?.nickname ?: baseContent),
                    cardNickname = card?.nickname,
                    cardUsername = card?.username,
                )
            }
            "link" -> {
                val link = XmlParse.linkInfo(xml)
                val title = link?.title ?: XmlParse.text(xml, "title")
                LinkMessageDto(
                    common.copy(content = title ?: link?.desc ?: ""),
                    appType = XmlParse.appType(xml),
                    linkTitle = title,
                    linkDesc = link?.desc,
                    linkUrl = link?.url,
                    linkSource = link?.source,
                    appThumbMd5 = link?.thumbMd5,
                    appThumbUrl = link?.thumbUrl,
                )
            }
            "file" -> {
                val file = XmlParse.fileInfo(xml)
                val title = file?.title ?: XmlParse.text(xml, "title")
                FileMessageDto(
                    common.copy(content = title ?: ""),
                    linkTitle = title,
                    fileSize = file?.size,
                    fileExt = file?.ext,
                    fileSource = file?.source,
                )
            }
            "quote" -> {
                val quote = XmlParse.messageQuote(xml)
                val title = XmlParse.text(xml, "title")
                val body = title ?: baseContent.takeIf { !it.contains("<") } ?: ""
                QuoteMessageDto(
                    common.copy(content = body),
                    quoteSender = quote?.sender,
                    quoteText = quote?.text,
                )
            }
            "transfer" -> {
                val transfer = XmlParse.transferInfo(xml)
                val content = listOfNotNull(transfer?.amount, transfer?.status).joinToString(" ").ifBlank { "微信转账" }
                TransferMessageDto(
                    common.copy(content = content),
                    payAmount = transfer?.amount,
                    payStatus = transfer?.status,
                )
            }
            "redpacket" -> {
                val redPacket = XmlParse.redPacketInfo(xml)
                RedPacketMessageDto(
                    common.copy(content = redPacket?.greeting ?: "微信红包"),
                    redPacketGreeting = redPacket?.greeting,
                    redPacketLabel = redPacket?.label,
                )
            }
            "miniprogram" -> {
                val mini = XmlParse.miniProgramInfo(xml)
                val title = XmlParse.text(xml, "title")
                MiniProgramMessageDto(
                    common.copy(content = title ?: mini?.appName ?: "小程序"),
                    appName = mini?.appName,
                    appIconUrl = mini?.iconUrl,
                    appThumbMd5 = mini?.thumbMd5,
                    appThumbUrl = mini?.thumbUrl,
                    linkTitle = title,
                )
            }
            "channels" -> {
                val channels = XmlParse.channelsInfo(xml)
                ChannelsMessageDto(
                    common.copy(content = channels?.desc ?: channels?.nickname ?: "视频号"),
                    finderNickname = channels?.nickname,
                    finderDesc = channels?.desc,
                    finderCoverUrl = channels?.coverUrl,
                    finderDuration = channels?.duration,
                )
            }
            "chatrecord" -> {
                val record = XmlParse.chatRecordInfo(xml)
                val title = XmlParse.text(xml, "title") ?: record?.title ?: "聊天记录"
                ChatRecordMessageDto(
                    common.copy(content = title),
                    linkTitle = title,
                    linkDesc = record?.desc,
                )
            }
            "solitaire" -> {
                val title = XmlParse.text(xml, "title") ?: ""
                SolitaireMessageDto(common.copy(content = title))
            }
            "channelslive" -> {
                val live = XmlParse.channelsLiveInfo(xml)
                val title = XmlParse.text(xml, "title") ?: "视频号直播"
                ChannelsLiveMessageDto(
                    common.copy(content = title),
                    linkTitle = title,
                    finderNickname = live?.nickname,
                    finderAvatar = live?.avatar,
                )
            }
            "pat" -> {
                val text = XmlParse.text(xml, "title") ?: XmlParse.systemText(xml)
                PatMessageDto(common.copy(content = text))
            }
            "sticker" -> {
                val thumb = XmlParse.appThumb(xml)
                val content = baseContent.takeIf { it.isNotBlank() && !it.contains("<") } ?: "[表情]"
                StickerMessageDto(
                    common.copy(content = content),
                    appThumbMd5 = thumb?.md5,
                    appThumbUrl = thumb?.url,
                )
            }
            "voip" -> VoipMessageDto(common.copy(content = XmlParse.systemText(xml)))
            "system" -> SystemMessageDto(common.copy(content = XmlParse.systemText(xml)))
            else -> OtherMessageDto(common.copy(content = ""))
        }
    }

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

    private fun stripSenderPrefix(content: String?, sender: String?): String {
        if (content == null) return ""
        val match = senderPrefix.find(content) ?: return content
        val prefix = match.groupValues[1]
        if (sender !=null && prefix != sender) return content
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

    private fun matchesKind(kind: String, filter: String?): Boolean {
        if (filter.isNullOrBlank() || filter == "all") return true
        if (filter == "system" && kind == "revoke") return true
        return kind == filter
    }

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

    private fun quote(identifier: String): String =
        "\"" + identifier.replace("\"", "\"\"") + "\""

    private data class FtsHit(
        val rowId: Long,
        val sessionId: Long,
        val sortSeq: Long,
        val messageLocalId: Long,
    )

    private companion object {
        private val WHITESPACE = Regex("""\s+""")
    }
}

private fun MessageDto.withSession(username: String, displayName: String): MessageDto {
    val common = asCommon().copy(sessionUsername = username, sessionDisplayName = displayName)
    return when (this) {
        is TextMessageDto -> TextMessageDto(common)
        is ImageMessageDto -> ImageMessageDto(common, imageMd5)
        is VoiceMessageDto -> VoiceMessageDto(common, voiceSeconds)
        is VideoMessageDto -> VideoMessageDto(common, videoMd5)
        is EmojiMessageDto -> EmojiMessageDto(common)
        is LocationMessageDto -> LocationMessageDto(common, locationName, locationLat, locationLng)
        is CardMessageDto -> CardMessageDto(common, cardNickname, cardUsername)
        is LinkMessageDto -> LinkMessageDto(common, appType, linkTitle, linkDesc, linkUrl, linkSource, appThumbMd5, appThumbUrl)
        is FileMessageDto -> FileMessageDto(common, linkTitle, fileSize, fileExt, fileSource)
        is QuoteMessageDto -> QuoteMessageDto(common, quoteSender, quoteText)
        is TransferMessageDto -> TransferMessageDto(common, payAmount, payStatus)
        is RedPacketMessageDto -> RedPacketMessageDto(common, redPacketGreeting, redPacketLabel, payStatus)
        is MiniProgramMessageDto -> MiniProgramMessageDto(common, appName, appIconUrl, appThumbMd5, appThumbUrl, linkTitle)
        is ChannelsMessageDto -> ChannelsMessageDto(common, finderNickname, finderDesc, finderCoverUrl, finderDuration)
        is ChatRecordMessageDto -> ChatRecordMessageDto(common, linkTitle, linkDesc)
        is SolitaireMessageDto -> SolitaireMessageDto(common)
        is ChannelsLiveMessageDto -> ChannelsLiveMessageDto(common, linkTitle, finderNickname, finderAvatar)
        is PatMessageDto -> PatMessageDto(common)
        is StickerMessageDto -> StickerMessageDto(common, appThumbMd5, appThumbUrl)
        is VoipMessageDto -> VoipMessageDto(common)
        is SystemMessageDto -> SystemMessageDto(common)
        is OtherMessageDto -> OtherMessageDto(common)
        is RevokeMessageDto -> RevokeMessageDto(common, revokeOfServerId, revokeOriginal)
    }
}
