package com.wechatsync.server.web

/**
 * 微信消息 XML 结构简单稳定,无需完整 XML 解析器。
 */
object XmlParse {

    private val TAG_CACHE = java.util.concurrent.ConcurrentHashMap<String, Regex>()

    /** 提取 <tag>...</tag> 的文本内容 */
    fun value(xml: String, tag: String): String? {
        val regex = TAG_CACHE.getOrPut(tag) {
            Regex("""<$tag>([\s\S]*?)</$tag>""", RegexOption.IGNORE_CASE)
        }
        return regex.find(xml)?.groupValues?.get(1)?.trim()?.takeIf { it.isNotEmpty() }
    }

    /** 提取 <tag attr="value"> 中的属性 */
    fun attribute(xml: String, tag: String, attr: String): String? {
        val regex = Regex("""<$tag\b[^>]*?\b$attr\s*=\s*["']([^"']*)["']""", RegexOption.IGNORE_CASE)
        return regex.find(xml)?.groupValues?.get(1)?.trim()?.takeIf { it.isNotEmpty() }
    }

    /** 从任意 XML 中提取第一个 md5/imgmd5 值(标签或属性) */
    fun md5(xml: String): String? {
        value(xml, "md5")?.let { return it }
        value(xml, "imgmd5")?.let { return it }
        Regex("""(?:md5|imgmd5)\s*=\s*["']?([a-fA-F0-9]{16,64})["']?""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1)?.let { return it }
        return null
    }

    /** 撤回系统消息:提取被撤回消息的 server_id(newmsgid/oldmsgid) */
    fun revokeServerId(xml: String): Long? {
        value(xml, "newmsgid")?.toLongOrNull()?.let { return it }
        value(xml, "oldmsgid")?.toLongOrNull()?.let { return it }
        value(xml, "msgid")?.toLongOrNull()?.let { return it }
        return null
    }

    fun isRevokeMessage(xml: String): Boolean =
        xml.contains("revokemsg", ignoreCase = true) ||
            xml.contains("<replacemsg>", ignoreCase = true) ||
            xml.contains("撤回了一条消息")

    /** 去掉 CDATA 包装并解码基础 XML 实体（微信 appmsg 的 `<des>` 常用 `&#x0A;`/`&#x20;`）。 */
    fun plain(raw: String?): String? {
        if (raw == null) return null
        var body = raw.trim()
        if (body.startsWith("<![CDATA[") && body.endsWith("]]>")) {
            body = body.substring(9, body.length - 3).trim()
        }
        body = Regex("""&#x([0-9a-fA-F]+);""").replace(body) { m ->
            val cp = m.groupValues[1].toIntOrNull(16)
            if (cp != null && cp in 0..0x10FFFF) String(Character.toChars(cp)) else m.value
        }
        body = Regex("""&#(\d+);""").replace(body) { m ->
            val cp = m.groupValues[1].toIntOrNull()
            if (cp != null && cp in 0..0x10FFFF) String(Character.toChars(cp)) else m.value
        }
        body = body
            .replace("&lt;", "<").replace("&gt;", ">")
            .replace("&quot;", "\"").replace("&apos;", "'")
            .replace("&amp;", "&")
        return body.takeIf { it.isNotEmpty() }
    }

    /** 取 tag 的纯文本：兼容 CDATA 包装与 XML 实体。 */
    fun text(xml: String, tag: String): String? = plain(value(xml, tag))

    /** 链接/卡片消息(local_type 49):标题与描述 */
    fun linkTitle(xml: String): String? {
        text(xml, "title")?.let { return it }
        return attribute(xml, "appmsg", "title")
    }

    fun linkDescription(xml: String): String? {
        text(xml, "des")?.let { return it }
        return text(xml, "description")
    }

    /** 朋友圈 XML:文本内容 */
    fun momentText(xml: String): String? {
        value(xml, "desc")?.let { return it }
        value(xml, "content")?.let { return it }
        return null
    }

    /** 朋友圈媒体项:url + 缩略图 + 解密 key + 类型(image/video)。 */
    data class MomentMediaInfo(val url: String, val thumb: String?, val key: String?, val token: String?, val kind: String)

    /**
     * 朋友圈 XML:媒体项。图片 key 在 `<url key="...">`，视频 key 在整条动态的 `<enc key="...">`。
     */
    fun momentMedia(xml: String): List<MomentMediaInfo> {
        val encKey = attribute(xml, "enc", "key")
        val items = mutableListOf<MomentMediaInfo>()
        val mediaRegex = Regex("""<media>([\s\S]*?)</media>""", RegexOption.IGNORE_CASE)
        for (media in mediaRegex.findAll(xml)) {
            val body = media.groupValues[1]
            val urlTag = Regex("""<url\b([^>]*)>([\s\S]*?)</url>""", RegexOption.IGNORE_CASE).find(body)
            val url = urlTag?.groupValues?.get(2)?.trim().orEmpty()
            if (url.isEmpty() || url.startsWith("file://")) continue
            val attrs = urlTag?.groupValues?.get(1).orEmpty()
            val urlKey = Regex("""\bkey\s*=\s*["']([^"']*)["']""").find(attrs)?.groupValues?.get(1)
            val urlToken = Regex("""\btoken\s*=\s*["']([^"']*)["']""").find(attrs)?.groupValues?.get(1)
            val thumbTag = Regex("""<thumb\b([^>]*)>([\s\S]*?)</thumb>""", RegexOption.IGNORE_CASE).find(body)
            val thumb = thumbTag?.groupValues?.get(2)?.trim()?.takeIf { it.isNotEmpty() }
            val thumbToken = thumbTag?.groupValues?.get(1)?.let { thumbAttrs ->
                Regex("""\btoken\s*=\s*["']([^"']*)["']""").find(thumbAttrs)?.groupValues?.get(1)
            }
            val token = urlToken ?: thumbToken ?: value(body, "token")
            val isVideo = url.contains("snsvideodownload", true) ||
                (!url.contains("vweixinthumb", true) && (url.contains(".mp4", true) || url.contains("video", true)))
            val key = if (isVideo) (encKey ?: urlKey) else (urlKey ?: encKey)
            items.add(MomentMediaInfo(url, thumb, key, token, if (isVideo) "video" else "image"))
        }
        if (items.isEmpty()) {
            val fallbackKey = encKey
            return momentUrls(xml).map { url ->
                val isVideo = url.contains("snsvideodownload", true) || url.contains(".mp4", true)
                MomentMediaInfo(url, null, fallbackKey, null, if (isVideo) "video" else "image")
            }
        }
        return items
    }

    data class MomentLikeInfo(val nickname: String, val userName: String)

    data class MomentCommentInfo(
        val id: String,
        val nickname: String,
        val userName: String,
        val content: String,
        val createTime: Long?,
        val refCommentId: String?,
        val refNickname: String?,
    )

    data class MomentLocationInfo(val name: String, val latitude: Double, val longitude: Double)

    /** 朋友圈点赞列表：`<like_user_list>` 内每个 `<user_comment>` 是一个点赞人。 */
    fun momentLikes(xml: String): List<MomentLikeInfo> {
        val list = Regex("""<like_user_list>([\s\S]*?)</like_user_list>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return emptyList()
        return Regex("""<user_comment>([\s\S]*?)</user_comment>""", RegexOption.IGNORE_CASE)
            .findAll(list)
            .mapNotNull { match ->
                val body = match.groupValues[1]
                val nickname = value(body, "nickname") ?: value(body, "nickName") ?: return@mapNotNull null
                MomentLikeInfo(nickname, value(body, "username") ?: "")
            }
            .toList()
    }

    /** 朋友圈评论：`<comment_user_list>`；ref_comment_id 在同一条动态内映射被回复人昵称。 */
    fun momentComments(xml: String): List<MomentCommentInfo> {
        val list = Regex("""<comment_user_list>([\s\S]*?)</comment_user_list>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return emptyList()
        val raw = Regex("""<user_comment>([\s\S]*?)</user_comment>""", RegexOption.IGNORE_CASE)
            .findAll(list)
            .mapNotNull { match ->
                val body = match.groupValues[1]
                val nickname = value(body, "nickname") ?: value(body, "nickName") ?: return@mapNotNull null
                MomentCommentInfo(
                    id = value(body, "comment_id") ?: "",
                    nickname = nickname,
                    userName = value(body, "username") ?: "",
                    content = value(body, "content") ?: "",
                    createTime = value(body, "create_time")?.toLongOrNull(),
                    refCommentId = value(body, "ref_comment_id")?.takeIf { it != "0" },
                    refNickname = null,
                )
            }
            .toList()
        val byId = raw.associateBy { it.id }
        return raw.map { comment ->
            comment.copy(refNickname = comment.refCommentId?.let { byId[it]?.nickname })
        }
    }

    /** 朋友圈位置：`<location ... poiName="..." latitude longitude />`，无地点名时返回 null。 */
    fun momentLocation(xml: String): MomentLocationInfo? {
        val attrs = Regex("""<location\b([^>]*)/?>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return null
        val name = attributeValue(attrs, "poiName") ?: attributeValue(attrs, "name") ?: return null
        if (name.isBlank()) return null
        return MomentLocationInfo(
            name = name,
            latitude = attributeValue(attrs, "latitude")?.toDoubleOrNull() ?: 0.0,
            longitude = attributeValue(attrs, "longitude")?.toDoubleOrNull() ?: 0.0,
        )
    }

    /** 位置消息：`<location x=".." y=".." poiname=".." label=".."/>`，取名称与经纬度。 */
    data class MessageLocation(val name: String?, val latitude: Double?, val longitude: Double?)

    fun messageLocation(xml: String): MessageLocation? {
        val attrs = Regex("""<location\b([^>]*)/?>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return null
        val name = attributeValue(attrs, "poiname")
            ?: attributeValue(attrs, "label")
            ?: attributeValue(attrs, "name")
        val latitude = (attributeValue(attrs, "x") ?: attributeValue(attrs, "latitude"))?.toDoubleOrNull()
        val longitude = (attributeValue(attrs, "y") ?: attributeValue(attrs, "longitude"))?.toDoubleOrNull()
        if (name.isNullOrBlank() && latitude == null && longitude == null) return null
        return MessageLocation(name?.takeIf { it.isNotBlank() }, latitude, longitude)
    }

    /** 语音消息时长（秒）：`<voicemsg length="毫秒"/>` 或 `<voice length="毫秒"/>`。 */
    fun voiceSeconds(xml: String): Int? {
        val attrs = Regex("""<voicemsg\b([^>]*)/?>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1)
            ?: Regex("""<voice\b([^>]*)/?>""", RegexOption.IGNORE_CASE).find(xml)?.groupValues?.get(1)
            ?: return null
        val millis = attributeValue(attrs, "length")?.toLongOrNull()
            ?: attributeValue(attrs, "voicelength")?.toLongOrNull()
            ?: return null
        if (millis <= 0) return null
        return ((millis + 999) / 1000).toInt()
    }

    /** 引用回复：`<refermsg><displayname>..</displayname><content>..</content></refermsg>`。 */
    data class MessageQuote(val sender: String?, val text: String?)

    fun messageQuote(xml: String): MessageQuote? {
        val body = Regex("""<refermsg>([\s\S]*?)</refermsg>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return null
        val sender = cleanQuoteSender(value(body, "displayname") ?: value(body, "fromusr"))
        val text = summarizeQuoteText(value(body, "content") ?: value(body, "title"))
        if (sender.isNullOrBlank() && text.isNullOrBlank()) return null
        return MessageQuote(sender, text)
    }

    /** 引用发送者常见形态 `昵称: wxid_xxx`，只保留昵称。 */
    private fun cleanQuoteSender(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val trimmed = raw.trim()
        val idx = trimmed.indexOf(": wxid_")
        if (idx > 0) return trimmed.substring(0, idx).trim().takeIf { it.isNotBlank() }
        val cleaned = Regex("""^(.*?):\s*wxid_[A-Za-z0-9_-]+$""", RegexOption.IGNORE_CASE)
            .find(trimmed)?.groupValues?.get(1)?.trim()
        return (cleaned ?: trimmed).takeIf { it.isNotBlank() }
    }

    /** 被引用消息可能是媒体/XML，摘要成用户可见文字而非原始 XML。 */
    private fun summarizeQuoteText(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val decoded = raw
            .replace("&lt;", "<").replace("&gt;", ">")
            .replace("&quot;", "\"").replace("&apos;", "'")
            .replace("&amp;", "&")
        if (!decoded.contains("<")) return raw.take(200)
        return when {
            decoded.contains("<img", ignoreCase = true) -> "[图片]"
            decoded.contains("<emoji", ignoreCase = true) -> "[表情]"
            decoded.contains("<voicemsg", ignoreCase = true) || decoded.contains("<voice", ignoreCase = true) -> "[语音]"
            decoded.contains("<videomsg", ignoreCase = true) || decoded.contains("<video", ignoreCase = true) -> "[视频]"
            decoded.contains("<location", ignoreCase = true) -> "[位置]"
            decoded.contains("<appmsg", ignoreCase = true) -> value(decoded, "title") ?: "[链接]"
            else -> decoded.replace(Regex("<[^>]+>"), "").trim().take(200).ifBlank { "[消息]" }
        }
    }

    /** 名片消息：`<appmsg><type>42</type><title>昵称</title><des>微信号</des>`。 */
    data class MessageCard(val nickname: String?, val username: String?)

    fun messageCard(xml: String): MessageCard? {
        val type = value(xml, "type")
        if (type == "42") {
            val nickname = value(xml, "title")
            val username = value(xml, "des")
            if (!nickname.isNullOrBlank() || !username.isNullOrBlank()) {
                return MessageCard(nickname?.takeIf { it.isNotBlank() }, username?.takeIf { it.isNotBlank() })
            }
        }
        val attrs = Regex("""<card\b([^>]*)/?>""", RegexOption.IGNORE_CASE)
            .find(xml)?.groupValues?.get(1) ?: return null
        val nickname = attributeValue(attrs, "nickname")
        val username = attributeValue(attrs, "username")
        if (nickname.isNullOrBlank() && username.isNullOrBlank()) return null
        return MessageCard(nickname?.takeIf { it.isNotBlank() }, username?.takeIf { it.isNotBlank() })
    }

    /** 应用消息子类型（`<appmsg><type>..</type>`）：5=链接、6=文件、19=聊天记录、33/36=小程序、42=名片、51=视频号、57=引用、2000=转账、2001=红包。 */
    fun appType(xml: String): Int? {
        // 小程序 `<weappinfo>` 里有自己的 `<type>2</type>`，且会出现在 appmsg 的 type 之前
        val cleaned = xml
            .replace(Regex("""<weappinfo>[\s\S]*?</weappinfo>""", RegexOption.IGNORE_CASE), "")
            .replace(Regex("""<refermsg>[\s\S]*?</refermsg>""", RegexOption.IGNORE_CASE), "")
            .replace(Regex("""<recorditem>[\s\S]*?</recorditem>""", RegexOption.IGNORE_CASE), "")
            .replace(Regex("""<appattach>[\s\S]*?</appattach>""", RegexOption.IGNORE_CASE), "")
        return text(cleaned, "type")?.toIntOrNull()
    }

    /** 转账（type 49 / appmsg type 2000）：`<wcpayinfo>` 里的金额与状态。 */
    data class TransferInfo(val amount: String?, val status: String?, val memo: String?)

    fun transferInfo(xml: String): TransferInfo {
        val body = value(xml, "wcpayinfo") ?: ""
        val amount = text(body, "feedesc") ?: text(xml, "feedesc")
        val subtype = text(body, "paysubtype") ?: text(xml, "paysubtype")
        val status = when (subtype) {
            "1" -> "待收款"
            "3" -> "已收款"
            "4" -> "已退还"
            else -> null
        }
        return TransferInfo(amount, status, text(body, "pay_memo") ?: text(xml, "pay_memo"))
    }

    /** 红包（type 49 / appmsg type 2001）：问候语与场景标签。 */
    data class RedPacketInfo(val greeting: String?, val label: String?)

    fun redPacketInfo(xml: String): RedPacketInfo {
        val body = value(xml, "wcpayinfo") ?: ""
        val greeting = text(body, "receivertitle")
            ?: text(body, "sendertitle")
            ?: text(body, "title")?.takeIf { it != "微信红包" }
            ?: "恭喜发财，大吉大利"
        return RedPacketInfo(greeting, text(body, "scenetext") ?: "微信红包")
    }

    /** 小程序（type 33/36）：标题、来源名、图标，以及 `<appattach>` 的封面缩略图引用。 */
    data class MiniProgramInfo(
        val title: String?,
        val appName: String?,
        val iconUrl: String?,
        val thumbMd5: String?,
        val thumbUrl: String?,
    )

    fun miniProgramInfo(xml: String): MiniProgramInfo {
        val attach = value(xml, "appattach") ?: ""
        val thumbUrl = text(xml, "thumburl")?.takeIf { it.startsWith("http://") || it.startsWith("https://") }
        return MiniProgramInfo(
            title = text(xml, "title"),
            appName = text(xml, "sourcedisplayname") ?: text(xml, "appname") ?: text(xml, "displayname"),
            iconUrl = text(xml, "weappiconurl"),
            thumbMd5 = text(attach, "cdnthumbmd5") ?: text(xml, "cdnthumbmd5"),
            thumbUrl = thumbUrl,
        )
    }

    /** 文件（type 6）：文件名、大小、扩展名与发送端来源（如“微信电脑版”）。 */
    data class FileInfo(val title: String?, val size: Long?, val ext: String?, val source: String?)

    fun fileInfo(xml: String): FileInfo {
        val attach = value(xml, "appattach") ?: ""
        val title = text(xml, "title")
        val ext = text(attach, "fileext")?.lowercase()
            ?: title?.substringAfterLast('.', "")?.lowercase()?.takeIf { it.isNotEmpty() && it.length <= 8 }
        val source = value(xml, "appinfo")?.let { text(it, "appname") }?.takeIf { it.isNotBlank() }
        return FileInfo(title, text(attach, "totallen")?.toLongOrNull(), ext, source)
    }

    /** appmsg 内部缩略图：优先 `appattach/cdnthumbmd5` 本地缓存，`thumburl` 为 http(s) 时可直接作为图片 URL。 */
    data class AppThumb(val md5: String?, val url: String?)

    fun appThumb(xml: String): AppThumb {
        val attach = value(xml, "appattach") ?: ""
        val urlCandidate = text(xml, "thumburl") ?: text(attach, "cdnthumburl")
        val url = urlCandidate?.takeIf { it.startsWith("http://") || it.startsWith("https://") }
        val md5 = text(attach, "cdnthumbmd5") ?: text(xml, "cdnthumbmd5")
        return AppThumb(md5, url)
    }

    /** 链接/视频链接/文字卡片（appmsg type 1/4/5 等）：标题、摘要、URL、子类型、缩略图与来源。 */
    data class LinkInfo(
        val title: String?,
        val desc: String?,
        val url: String?,
        val appType: Int?,
        val thumbMd5: String?,
        val thumbUrl: String?,
        val source: String?,
    )

    fun linkInfo(xml: String): LinkInfo {
        val thumb = appThumb(xml)
        val source = text(xml, "sourcedisplayname")?.takeIf { it.isNotBlank() }
            ?: value(xml, "appinfo")?.let { text(it, "appname") }?.takeIf { it.isNotBlank() }
        return LinkInfo(
            title = text(xml, "title"),
            desc = text(xml, "des") ?: text(xml, "description"),
            url = text(xml, "url"),
            appType = appType(xml),
            thumbMd5 = thumb.md5,
            thumbUrl = thumb.url,
            source = source,
        )
    }

    /** 视频号直播/商品分享（appmsg type 50）：`<findernamecard>` 的昵称与头像。 */
    data class ChannelsLiveInfo(val nickname: String?, val avatar: String?)

    fun channelsLiveInfo(xml: String): ChannelsLiveInfo {
        val card = value(xml, "findernamecard") ?: xml
        return ChannelsLiveInfo(nickname = text(card, "nickname"), avatar = text(card, "avatar"))
    }

    /**
     * 系统提示文本：处理 `replacemsg`、`sysmsgtemplate` 占位符、撤回、群置顶、VOIP 气泡等。
     * 不直接暴露 XML；`mmchatroomtopmsg` 等内部状态返回空字符串。
     */
    fun systemText(xml: String): String {
        val raw = xml.trim()
        if (raw.isEmpty()) return ""
        if (!raw.startsWith("<")) return plain(raw) ?: ""
        value(raw, "replacemsg")?.let(::plain)?.let { if (it.isNotBlank()) return it }
        when (attribute(raw, "sysmsg", "type")?.lowercase()) {
            "mmchatroomtopmsg" -> return ""
            "revokemsg" -> {
                val body = value(raw, "revokemsg") ?: raw
                text(body, "content")?.let { return it }
            }
        }
        val tmplBody = value(raw, "sysmsgtemplate") ?: raw
        val contentTemplate = value(tmplBody, "content_template") ?: tmplBody
        val template = text(contentTemplate, "template") ?: text(contentTemplate, "plain")
        if (template != null) {
            val links = value(tmplBody, "link_list") ?: ""
            val names = HashMap<String, String>()
            Regex("""<link\b[^>]*\bname="([^"]+)"[^>]*>([\s\S]*?)</link>""", RegexOption.IGNORE_CASE)
                .findAll(links).forEach { match ->
                    val key = match.groupValues[1]
                    val body = match.groupValues[2]
                    val members = value(body, "memberlist") ?: body
                    val member = Regex("""<member>([\s\S]*?)</member>""", RegexOption.IGNORE_CASE)
                        .find(members)?.groupValues?.get(1)
                    val label = member?.let { text(it, "nickname") ?: text(it, "title") }
                        ?: text(body, "nickname") ?: text(body, "title")
                    if (!label.isNullOrBlank()) names[key] = label
                }
            val rendered = Regex("""\$([^$]+)\$""").replace(template) { m -> names[m.groupValues[1]] ?: m.value }
            return rendered.trim()
        }
        value(raw, "VoIPBubbleMsg")?.let { body -> text(body, "msg")?.let { return it } }
        text(raw, "msg")?.let { if (!it.startsWith("<")) return it }
        return ""
    }

    /** 视频号（type 49 / appmsg type 51）：`<finderFeed>` 的封面、作者与描述。 */
    data class ChannelsInfo(
        val nickname: String?,
        val desc: String?,
        val coverUrl: String?,
        val avatar: String?,
        val duration: Int?,
    )

    fun channelsInfo(xml: String): ChannelsInfo {
        val feed = value(xml, "finderFeed") ?: xml
        val cover = Regex("""<coverUrl>([\s\S]*?)</coverUrl>""", RegexOption.IGNORE_CASE)
            .find(feed)?.groupValues?.get(1)?.let(::plain)
            ?: text(feed, "thumbUrl")
        val duration = text(feed, "videoPlayDuration")?.toDoubleOrNull()?.toInt()
            ?: text(feed, "duration")?.toDoubleOrNull()?.toInt()
        return ChannelsInfo(
            nickname = text(feed, "nickname") ?: text(feed, "nickName"),
            desc = text(feed, "desc"),
            coverUrl = cover,
            avatar = text(feed, "avatar"),
            duration = duration,
        )
    }

    /** 聊天记录卡片（type 19）：标题、预览文本、记录条数。 */
    data class ChatRecordInfo(val title: String?, val desc: String?, val count: Int?)

    fun chatRecordInfo(xml: String): ChatRecordInfo {
        val title = text(xml, "title") ?: "聊天记录"
        val record = plain(value(xml, "recorditem"))
        var desc = text(xml, "des")
        if (desc.isNullOrBlank() && record != null) desc = value(record, "info")?.let(::plain)
        val count = record?.let { Regex("""<dataitem\b""", RegexOption.IGNORE_CASE).findAll(it).count() }?.takeIf { it > 0 }
            ?: Regex("""<datalist[^>]*\bcount\s*=\s*["'](\d+)["']""", RegexOption.IGNORE_CASE)
                .find(record ?: "")?.groupValues?.get(1)?.toIntOrNull()
        return ChatRecordInfo(title, desc, count)
    }

    private fun attributeValue(attrs: String, name: String): String? =
        Regex("""\b$name\s*=\s*["']([^"']*)["']""", RegexOption.IGNORE_CASE)
            .find(attrs)?.groupValues?.get(1)?.trim()?.takeIf { it.isNotEmpty() }

    /** 朋友圈 XML:图片/视频 URL 列表(CDN 直链,前端直接加载) */
    fun momentUrls(xml: String): List<String> {
        val urls = mutableListOf<String>()
        for (m in Regex("""<url[^>]*>([\s\S]*?)</url>""", RegexOption.IGNORE_CASE).findAll(xml)) {
            urls.add(m.groupValues[1].trim())
        }
        // 兼容 url 属性形式
        for (m in Regex("""<url\b[^>]*?\burl\s*=\s*["']([^"']+)["']""", RegexOption.IGNORE_CASE).findAll(xml)) {
            urls.add(m.groupValues[1].trim())
        }
        return urls.distinct().filter { it.isNotEmpty() && !it.startsWith("file://") }
    }
}
