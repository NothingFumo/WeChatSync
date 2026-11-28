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
