package com.wechatsync.server.web

import com.wechatsync.server.storage.StorageLayout
import kotlinx.serialization.Serializable
import java.nio.file.Files
import java.nio.file.Path
import java.sql.Connection
import java.sql.DriverManager
import java.util.Locale

@Serializable
data class AccountInfo(val wxid: String, val hasKeys: Boolean, val sessionCount: Int)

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
)

@Serializable
data class MessageDto(
    val localId: Long,
    val serverId: Long?,
    val localType: Int,
    val createTime: Long,
    val sortSeq: Long,
    val isSend: Boolean,
    val sender: String?,
    val content: String?,
    val imageMd5: String?,
    val videoMd5: String?,
    val isRevoke: Boolean,
    val revokeOfServerId: Long?,
    val revokeOriginal: String?,
)

@Serializable
data class MessagePage(val messages: List<MessageDto>, val nextBefore: Long?)

@Serializable
data class ContactDto(
    val username: String,
    val displayName: String,
    val localType: Int?,
    val avatarMd5: String?,
)

@Serializable
data class MomentDto(
    val tid: Long,
    val userName: String,
    val text: String?,
    val urls: List<String>,
)

/**
 * 网页端数据查询:全部读取行级同步重建的明文 SQLite。
 * 消息表跨 message_*.db.sqlite 聚合,按 sort_seq 全局排序分页。
 */
class WebQueries(private val layout: StorageLayout) {
    private val log = org.slf4j.LoggerFactory.getLogger("WebQueries")

    fun accounts(): List<AccountInfo> {
        val dir = layout.accountsDir
        if (!Files.isDirectory(dir)) return emptyList()
        return runCatching {
            Files.list(dir).use { s ->
                s.filter { Files.isDirectory(it) }
                    .map { it.fileName.toString() }
                    .sorted()
                    .map { wxid ->
                        AccountInfo(
                            wxid = wxid,
                            hasKeys = Files.isDirectory(layout.keysDir(wxid)) &&
                                Files.list(layout.keysDir(wxid)).use { st -> st.findAny().isPresent },
                            sessionCount = runCatching { sessions(wxid).size }.getOrDefault(0),
                        )
                    }.toList()
            }
        }.getOrDefault(emptyList())
    }

    // ---- 会话 ----

    fun sessions(wxid: String): List<SessionDto> {
        val db = openDb(wxid, "db_storage/session/session.db") ?: return emptyList()
        val contactMap = contactDisplayNames(wxid)
        val result = mutableListOf<SessionDto>()
        db.use { conn ->
            runCatching {
                conn.createStatement().use { st ->
                    st.executeQuery(
                        """SELECT username, type, unread_count, summary, last_timestamp,
                                  sort_timestamp, last_msg_type
                           FROM SessionTable
                           WHERE is_hidden IS NULL OR is_hidden != 1
                           ORDER BY COALESCE(sort_timestamp, 0) DESC"""
                    ).use { rs ->
                        while (rs.next()) {
                            val username = rs.getString("username") ?: continue
                            val c = contactMap[username]
                            result += SessionDto(
                                username = username,
                                displayName = c ?: username,
                                type = rs.getInt("type"),
                                summary = rs.getString("summary"),
                                lastTimestamp = rs.getLong("last_timestamp").takeIf { !rs.wasNull() },
                                sortTimestamp = rs.getLong("sort_timestamp").takeIf { !rs.wasNull() },
                                lastMsgType = rs.getInt("last_msg_type").takeIf { !rs.wasNull() },
                                unreadCount = rs.getInt("unread_count").takeIf { !rs.wasNull() },
                                avatarMd5 = null,
                            )
                        }
                    }
                }
            }
        }
        return result
    }

    private fun contactDisplayNames(wxid: String): Map<String, String> {
        val db = openDb(wxid, "db_storage/contact/contact.db") ?: return emptyMap()
        val map = HashMap<String, String>()
        db.use { conn ->
            runCatching {
                conn.createStatement().use { st ->
                    st.executeQuery(
                        "SELECT username, COALESCE(NULLIF(remark,''), NULLIF(nick_name,''), username) AS name FROM contact"
                    ).use { rs ->
                        while (rs.next()) {
                            val u = rs.getString("username") ?: continue
                            map[u] = rs.getString("name")
                        }
                    }
                }
            }
        }
        return map
    }

    // ---- 消息(跨库聚合) ----

    fun messages(wxid: String, session: String, before: Long?, limit: Int): MessagePage {
        val table = "Msg_${md5Hex(session)}"
        val myRowId = myRowId(wxid)
        val perDb = mutableListOf<List<MessageDto>>()
        val revokeRefs = mutableListOf<Pair<MessageDto, Long>>()

        for (dbPath in messageDbFiles(wxid)) {
            val conn = runCatching { DriverManager.getConnection("jdbc:sqlite:${dbPath.toAbsolutePath()}") }.getOrNull()
                ?: continue
            conn.use { c ->
                if (!hasTable(c, table)) return@use
                val sql = buildString {
                    append("SELECT local_id, server_id, local_type, create_time, sort_seq, real_sender_id, message_content FROM ")
                    append("\"$table\"")
                    append(" WHERE ")
                    if (before != null) append("COALESCE(sort_seq, create_time * 1000) < $before") else append("1=1")
                    append(" ORDER BY COALESCE(sort_seq, create_time * 1000) DESC LIMIT $limit")
                }
                val dbRows = mutableListOf<MessageDto>()
                try {
                    c.createStatement().use { st ->
                        st.executeQuery(sql).use { rs ->
                            while (rs.next()) {
                                val dto = rowToMessage(rs, myRowId, table, c)
                                if (dto != null) {
                                    if (dto.isRevoke && dto.revokeOfServerId != null) {
                                        revokeRefs += dto to dto.revokeOfServerId
                                    }
                                    dbRows += dto
                                }
                            }
                        }
                    }
                } catch (e: Throwable) {
                    log.warn("消息查询失败 {}: {} SQL={}", table, e.message, sql)
                }
                perDb += dbRows
            }
        }

        // k 路归并:每库结果已按 sort_seq 降序(表达式索引),取前 limit
        val page = kWayMerge(perDb, limit)
        val nextBefore = page.lastOrNull()?.sortSeq

        // 撤回关联:revokeOfServerId → 原消息行内容(触发器保留行)
        val originals = HashMap<Long, String>()
        if (revokeRefs.isNotEmpty()) {
            val ids = revokeRefs.map { it.second }.distinct()
            for (dbPath in messageDbFiles(wxid)) {
                val conn = runCatching { DriverManager.getConnection("jdbc:sqlite:${dbPath.toAbsolutePath()}") }.getOrNull()
                    ?: continue
                conn.use { c ->
                    if (!hasTable(c, table)) return@use
                    runCatching {
                        val placeholders = ids.joinToString(",")
                        c.createStatement().use { st ->
                            st.executeQuery(
                                "SELECT server_id, local_type, message_content FROM \"$table\" WHERE server_id IN ($placeholders)"
                            ).use { rs ->
                                while (rs.next()) {
                                    originals[rs.getLong("server_id")] =
                                        renderOriginal(rs.getInt("local_type"), rs.getString("message_content"))
                                }
                            }
                        }
                    }
                }
            }
        }
        val enriched = page.map { msg ->
            if (msg.isRevoke && msg.revokeOfServerId != null) msg.copy(revokeOriginal = originals[msg.revokeOfServerId])
            else msg
        }
        return MessagePage(enriched, nextBefore)
    }

    private fun rowToMessage(
        rs: java.sql.ResultSet,
        myRowId: Long?,
        table: String,
        conn: Connection,
    ): MessageDto? {
        val localType = rs.getInt("local_type")
        val content = rs.getString("message_content")
        val createTime = rs.getLong("create_time")
        val sortSeq = rs.getLong("sort_seq").takeIf { it > 0 } ?: (createTime * 1000)
        val senderRowId = rs.getLong("real_sender_id").takeIf { !rs.wasNull() }
        val sender = senderRowId?.let { userNameById(conn, it) }
        val isSend = senderRowId != null && senderRowId == myRowId

        val isRevoke = (localType == 10000 || localType == 10002) &&
            content != null && XmlParse.isRevokeMessage(content)
        val revokeServerId = if (isRevoke && content != null) XmlParse.revokeServerId(content) else null

        return MessageDto(
            localId = rs.getLong("local_id"),
            serverId = rs.getLong("server_id").takeIf { !rs.wasNull() },
            localType = localType,
            createTime = createTime,
            sortSeq = sortSeq,
            isSend = isSend,
            sender = sender,
            content = content,
            imageMd5 = if (localType == 3) XmlParse.md5(content ?: "") else null,
            videoMd5 = if (localType == 43) XmlParse.md5(content ?: "") else null,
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
                if (seq > bestSeq) { bestSeq = seq; best = i }
            }
            if (best < 0) break
            result.add(lists[best][cursor[best]])
            cursor[best]++
        }
        return result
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

    private fun userNameById(conn: Connection, rowId: Long): String? {
        return runCatching {
            conn.createStatement().use { st ->
                st.executeQuery("SELECT user_name FROM Name2Id WHERE rowid = $rowId").use { rs ->
                    if (rs.next()) rs.getString(1) else null
                }
            }
        }.getOrNull()
    }

    /** 我的 wxid 在消息库 Name2Id 中的 rowid(判断 isSend) */
    private fun myRowId(wxid: String): Long? {
        val myWxid = cleanWxid(wxid) ?: return null
        for (dbPath in messageDbFiles(wxid)) {
            val conn = runCatching { DriverManager.getConnection("jdbc:sqlite:${dbPath.toAbsolutePath()}") }.getOrNull()
                ?: continue
            conn.use { c ->
                val found = runCatching {
                    c.prepareStatement("SELECT rowid FROM Name2Id WHERE user_name = ? LIMIT 1").use { ps ->
                        ps.setString(1, myWxid)
                        ps.executeQuery().use { rs -> if (rs.next()) rs.getLong(1) else null }
                    }
                }.getOrNull()
                if (found != null) return found
            }
        }
        return null
    }

    // ---- 联系人 ----

    fun contacts(wxid: String): List<ContactDto> {
        val db = openDb(wxid, "db_storage/contact/contact.db") ?: return emptyList()
        val result = mutableListOf<ContactDto>()
        db.use { conn ->
            try {
                conn.createStatement().use { st ->
                    st.executeQuery(
                        """SELECT username, local_type, remark, nick_name, head_img_md5
                           FROM contact
                           WHERE username IS NOT NULL AND (delete_flag IS NULL OR delete_flag = 0)
                           ORDER BY COALESCE(NULLIF(remark,''), nick_name, username) COLLATE NOCASE"""
                    ).use { rs ->
                        while (rs.next()) {
                            val username = rs.getString("username") ?: continue
                            val remark = rs.getString("remark")
                            val nick = rs.getString("nick_name")
                            result += ContactDto(
                                username = username,
                                displayName = remark?.takeIf { it.isNotBlank() } ?: nick ?: username,
                                localType = rs.getInt("local_type").takeIf { !rs.wasNull() },
                                avatarMd5 = rs.getString("head_img_md5"),
                            )
                        }
                    }
                }
            } catch (e: Throwable) {
                log.warn("联系人查询失败: {}", e.message)
            }
        }
        return result
    }

    // ---- 朋友圈 ----

    fun moments(wxid: String, before: Long?, limit: Int): List<MomentDto> {
        val db = openDb(wxid, "db_storage/sns/sns.db") ?: return emptyList()
        val result = mutableListOf<MomentDto>()
        db.use { conn ->
            runCatching {
                val sql = buildString {
                    append("SELECT tid, user_name, content FROM SnsTimeLine")
                    if (before != null) append(" WHERE tid < $before")
                    append(" ORDER BY tid DESC LIMIT $limit")
                }
                conn.createStatement().use { st ->
                    st.executeQuery(sql).use { rs ->
                        while (rs.next()) {
                            val content = rs.getString("content")
                            result += MomentDto(
                                tid = rs.getLong("tid"),
                                userName = rs.getString("user_name"),
                                text = content?.let { XmlParse.momentText(it) },
                                urls = content?.let { XmlParse.momentUrls(it) } ?: emptyList(),
                            )
                        }
                    }
                }
            }
        }
        return result
    }

    // ---- 媒体定位 ----

    /** 图片:mirror/msg/attach/{sessionMd5}/{yyyy-MM}/Img/{md5}.dat,优先高清,回退缩略图 */
    fun resolveImageDat(wxid: String, session: String, md5: String, createTime: Long?): Path? {
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val sessionDir = md5Hex(session)
        val month = createTime?.let { java.time.Instant.ofEpochSecond(it).toString().substring(0, 7) }
        val base = layout.mirrorDir(wxid).resolve("msg/attach/$sessionDir")
        val candidates = mutableListOf<Path>()
        if (month != null) {
            candidates.add(base.resolve("$month/Img/$md5.dat"))
            candidates.add(base.resolve("$month/Img/${md5}_t.dat"))
        }
        candidates.add(base.resolve("Img/$md5.dat"))
        for (p in candidates) if (Files.isRegularFile(p)) return p
        // 目录扫描兜底(按 md5 文件名)
        return scanForDat(base, md5)
    }

    /** 视频:mirror/msg/video/{yyyy-MM}/{md5}.mp4(未加密) */
    fun resolveVideoFile(wxid: String, md5: String, createTime: Long?): Path? {
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val base = layout.mirrorDir(wxid).resolve("msg/video")
        val month = createTime?.let { java.time.Instant.ofEpochSecond(it).toString().substring(0, 7) }
        val candidates = mutableListOf<Path>()
        if (month != null) candidates.add(base.resolve("$month/$md5.mp4"))
        candidates.add(base.resolve("$md5.mp4"))
        for (p in candidates) if (Files.isRegularFile(p)) return p
        return null
    }

    /** 头像:mirror/temp/head_image/{md5}(无扩展名) */
    fun resolveAvatar(wxid: String, md5: String?): Path? {
        if (md5.isNullOrBlank()) return null
        if (!StorageLayout.MD5_PATTERN.matches(md5)) return null
        val base = layout.mirrorDir(wxid).resolve("temp/head_image")
        val exact = base.resolve(md5)
        if (Files.isRegularFile(exact)) return exact
        // 部分头像带扩展名
        for (ext in listOf(".jpg", ".png", ".jpeg")) {
            val p = base.resolve("$md5$ext")
            if (Files.isRegularFile(p)) return p
        }
        return null
    }

    private fun scanForDat(root: Path, md5: String): Path? {
        if (!Files.isDirectory(root)) return null
        return runCatching {
            Files.walk(root, 4).use { s ->
                s.filter { Files.isRegularFile(it) }
                    .filter { it.fileName.toString().lowercase(Locale.ROOT).startsWith(md5) }
                    .findFirst().orElse(null)
            }
        }.getOrNull()
    }

    // ---- 基础设施 ----

    private fun openDb(wxid: String, relPath: String): Connection? {
        val path = layout.resolveDbTarget(wxid, relPath) ?: return null
        if (!Files.isRegularFile(path)) return null
        return runCatching { DriverManager.getConnection("jdbc:sqlite:${path.toAbsolutePath()}") }
            .onFailure { println("OPENDB ERROR for $relPath: $it") }
            .getOrNull()
    }

    private fun messageDbFiles(wxid: String): List<Path> {
        val dir = layout.dbDir(wxid).resolve("db_storage/message")
        if (!Files.isDirectory(dir)) return emptyList()
        return runCatching {
            Files.list(dir).use { s ->
                s.filter { it.fileName.toString().startsWith("message_") && it.fileName.toString().endsWith(".sqlite") }
                    .sorted().toList()
            }
        }.getOrDefault(emptyList())
    }

    private fun hasTable(conn: Connection, table: String): Boolean {
        return runCatching {
            conn.createStatement().use { st ->
                st.executeQuery(
                    "SELECT 1 FROM sqlite_master WHERE type='table' AND name='$table'"
                ).use { rs -> rs.next() }
            }
        }.getOrDefault(false)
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
