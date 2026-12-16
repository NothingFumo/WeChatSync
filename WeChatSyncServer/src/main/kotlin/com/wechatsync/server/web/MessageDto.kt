package com.wechatsync.server.web

import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonClassDiscriminator

internal data class MessageCommon(
    val localId: Long,
    val serverId: Long?,
    val createTime: Long,
    val sortSeq: Long,
    val isSend: Boolean,
    val sender: String?,
    val content: String,
    val senderDisplayName: String? = null,
    val sessionUsername: String? = null,
    val sessionDisplayName: String? = null,
)

@Suppress("LongParameterList")
@OptIn(ExperimentalSerializationApi::class)
@Serializable
@JsonClassDiscriminator("kind")
sealed class MessageDto {
    abstract val localId: Long
    abstract val serverId: Long?
    abstract val createTime: Long
    abstract val sortSeq: Long
    abstract val isSend: Boolean
    abstract val sender: String?
    abstract val content: String
    abstract val senderDisplayName: String?
    abstract val sessionUsername: String?
    abstract val sessionDisplayName: String?
}

@Suppress("LongParameterList")
@Serializable
@SerialName("text")
class TextMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("image")
class ImageMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val imageMd5: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, imageMd5: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, imageMd5,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("voice")
class VoiceMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val voiceSeconds: Int? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, voiceSeconds: Int? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, voiceSeconds,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("video")
class VideoMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val videoMd5: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, videoMd5: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, videoMd5,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("emoji")
class EmojiMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("location")
class LocationMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val locationName: String? = null,
    val locationLat: Double? = null,
    val locationLng: Double? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, locationName: String? = null, locationLat: Double? = null, locationLng: Double? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, locationName, locationLat, locationLng,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("card")
class CardMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val cardNickname: String? = null,
    val cardUsername: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, cardNickname: String? = null, cardUsername: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, cardNickname, cardUsername,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("link")
class LinkMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val appType: Int? = null,
    val linkTitle: String? = null,
    val linkDesc: String? = null,
    val linkUrl: String? = null,
    val linkSource: String? = null,
    val appThumbMd5: String? = null,
    val appThumbUrl: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, appType: Int? = null, linkTitle: String? = null, linkDesc: String? = null, linkUrl: String? = null, linkSource: String? = null, appThumbMd5: String? = null, appThumbUrl: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, appType, linkTitle, linkDesc, linkUrl, linkSource, appThumbMd5, appThumbUrl,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("file")
class FileMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val linkTitle: String? = null,
    val fileSize: Long? = null,
    val fileExt: String? = null,
    val fileSource: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, linkTitle: String? = null, fileSize: Long? = null, fileExt: String? = null, fileSource: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, linkTitle, fileSize, fileExt, fileSource,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("quote")
class QuoteMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val quoteSender: String? = null,
    val quoteText: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, quoteSender: String? = null, quoteText: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, quoteSender, quoteText,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("transfer")
class TransferMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val payAmount: String? = null,
    val payStatus: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, payAmount: String? = null, payStatus: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, payAmount, payStatus,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("redpacket")
class RedPacketMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val redPacketGreeting: String? = null,
    val redPacketLabel: String? = null,
    val payStatus: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, redPacketGreeting: String? = null, redPacketLabel: String? = null, payStatus: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, redPacketGreeting, redPacketLabel, payStatus,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("miniprogram")
class MiniProgramMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val appName: String? = null,
    val appIconUrl: String? = null,
    val appThumbMd5: String? = null,
    val appThumbUrl: String? = null,
    val linkTitle: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, appName: String? = null, appIconUrl: String? = null, appThumbMd5: String? = null, appThumbUrl: String? = null, linkTitle: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, appName, appIconUrl, appThumbMd5, appThumbUrl, linkTitle,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("channels")
class ChannelsMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val finderNickname: String? = null,
    val finderDesc: String? = null,
    val finderCoverUrl: String? = null,
    val finderDuration: Int? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, finderNickname: String? = null, finderDesc: String? = null, finderCoverUrl: String? = null, finderDuration: Int? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, finderNickname, finderDesc, finderCoverUrl, finderDuration,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("chatrecord")
class ChatRecordMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val linkTitle: String? = null,
    val linkDesc: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, linkTitle: String? = null, linkDesc: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, linkTitle, linkDesc,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("solitaire")
class SolitaireMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("channelslive")
class ChannelsLiveMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val linkTitle: String? = null,
    val finderNickname: String? = null,
    val finderAvatar: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, linkTitle: String? = null, finderNickname: String? = null, finderAvatar: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, linkTitle, finderNickname, finderAvatar,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("pat")
class PatMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("sticker")
class StickerMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val appThumbMd5: String? = null,
    val appThumbUrl: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, appThumbMd5: String? = null, appThumbUrl: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, appThumbMd5, appThumbUrl,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("voip")
class VoipMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("system")
class SystemMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("other")
class OtherMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName,
    )
}

@Suppress("LongParameterList")
@Serializable
@SerialName("revoke")
class RevokeMessageDto(
    override val localId: Long,
    override val serverId: Long?,
    override val createTime: Long,
    override val sortSeq: Long,
    override val isSend: Boolean,
    override val sender: String?,
    override val content: String,
    override val senderDisplayName: String? = null,
    override val sessionUsername: String? = null,
    override val sessionDisplayName: String? = null,
    val revokeOfServerId: Long? = null,
    val revokeOriginal: String? = null,
) : MessageDto() {
    internal constructor(common: MessageCommon, revokeOfServerId: Long? = null, revokeOriginal: String? = null) : this(
        common.localId, common.serverId, common.createTime, common.sortSeq, common.isSend, common.sender, common.content, common.senderDisplayName, common.sessionUsername, common.sessionDisplayName, revokeOfServerId, revokeOriginal,
    )
}

internal fun MessageDto.asCommon(): MessageCommon = MessageCommon(
    localId = localId,
    serverId = serverId,
    createTime = createTime,
    sortSeq = sortSeq,
    isSend = isSend,
    sender = sender,
    content = content,
    senderDisplayName = senderDisplayName,
    sessionUsername = sessionUsername,
    sessionDisplayName = sessionDisplayName,
)

internal fun MessageDto.kindName(): String = when (this) {
    is TextMessageDto -> "text"
    is ImageMessageDto -> "image"
    is VoiceMessageDto -> "voice"
    is VideoMessageDto -> "video"
    is EmojiMessageDto -> "emoji"
    is LocationMessageDto -> "location"
    is CardMessageDto -> "card"
    is LinkMessageDto -> "link"
    is FileMessageDto -> "file"
    is QuoteMessageDto -> "quote"
    is TransferMessageDto -> "transfer"
    is RedPacketMessageDto -> "redpacket"
    is MiniProgramMessageDto -> "miniprogram"
    is ChannelsMessageDto -> "channels"
    is ChatRecordMessageDto -> "chatrecord"
    is SolitaireMessageDto -> "solitaire"
    is ChannelsLiveMessageDto -> "channelslive"
    is PatMessageDto -> "pat"
    is StickerMessageDto -> "sticker"
    is VoipMessageDto -> "voip"
    is SystemMessageDto -> "system"
    is OtherMessageDto -> "other"
    is RevokeMessageDto -> "revoke"
}
