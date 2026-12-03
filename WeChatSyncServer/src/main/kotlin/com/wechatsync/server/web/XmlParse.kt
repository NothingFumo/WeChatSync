package com.wechatsync.server.web

/**
 * 微信消息 XML 轻量解析(正则风格,与 WeFlow extractXmlValue 语义一致)。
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

    /** 链接/卡片消息(local_type 49):标题与描述 */
    fun linkTitle(xml: String): String? {
        value(xml, "title")?.let { return it }
        return attribute(xml, "appmsg", "title")
    }

    fun linkDescription(xml: String): String? {
        value(xml, "des")?.let { return it }
        return value(xml, "description")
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
