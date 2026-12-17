package com.wechatsync.server.web

/**
 * 朋友圈内容投影与类型过滤纯 module：把一行原始 XML 与联系人为空信息映射为 MomentDto，
 * 并提供 kind 过滤。不触库，可直接单测；SQL 过滤与游标分页由 WebQueries 负责。
 */
internal object MomentProjection {
    private val nicknameRegex = Regex("<nickname>([^<]*)</nickname>")

    fun toDto(
        tid: Long,
        userName: String,
        content: String?,
        contactName: String?,
        avatarMd5: String?,
    ): MomentDto {
        val contactDisplay = contactName?.takeIf { it != userName }
        val xmlNickname = content?.let { nicknameRegex.find(it)?.groupValues?.get(1) }
            ?.takeIf { it.isNotBlank() }
        return MomentDto(
            tid = tid,
            createTime = (tid ushr 23) / 1000,
            userName = userName,
            nickname = contactDisplay ?: xmlNickname,
            avatarMd5 = avatarMd5,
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
    }

    fun matchesKind(moment: MomentDto, kind: String?): Boolean = when (kind) {
        null, "", "all" -> true
        "image" -> moment.media.any { it.kind == "image" }
        "video" -> moment.media.any { it.kind == "video" }
        "location" -> moment.location != null
        "text" -> moment.media.isEmpty() && moment.location == null && !moment.text.isNullOrBlank()
        else -> true
    }
}
