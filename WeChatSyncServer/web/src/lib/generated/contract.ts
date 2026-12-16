// 本文件由 Gradle 任务 generateWebContract 从 Kotlin serializer 自动生成，请勿手改。

export interface Account {
  wxid: string
  hasKeys: boolean
  sessionCount: number
  nickname?: string | null
  avatarMd5?: string | null
}

export interface Session {
  username: string
  displayName: string
  type: number
  summary: string | null
  lastTimestamp: number | null
  sortTimestamp: number | null
  lastMsgType: number | null
  unreadCount: number | null
  avatarMd5: string | null
  category?: string | null
  lastSenderDisplayName?: string | null
  draft?: string | null
}

export interface CardMessage {
  kind: 'card'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  cardNickname?: string | null
  cardUsername?: string | null
}

export interface ChannelsMessage {
  kind: 'channels'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  finderNickname?: string | null
  finderDesc?: string | null
  finderCoverUrl?: string | null
  finderDuration?: number | null
}

export interface ChannelsLiveMessage {
  kind: 'channelslive'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  linkTitle?: string | null
  finderNickname?: string | null
  finderAvatar?: string | null
}

export interface ChatRecordMessage {
  kind: 'chatrecord'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  linkTitle?: string | null
  linkDesc?: string | null
}

export interface EmojiMessage {
  kind: 'emoji'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface FileMessage {
  kind: 'file'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  linkTitle?: string | null
  fileSize?: number | null
  fileExt?: string | null
  fileSource?: string | null
}

export interface ImageMessage {
  kind: 'image'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  imageMd5?: string | null
}

export interface LinkMessage {
  kind: 'link'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  appType?: number | null
  linkTitle?: string | null
  linkDesc?: string | null
  linkUrl?: string | null
  linkSource?: string | null
  appThumbMd5?: string | null
  appThumbUrl?: string | null
}

export interface LocationMessage {
  kind: 'location'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  locationName?: string | null
  locationLat?: number | null
  locationLng?: number | null
}

export interface MiniProgramMessage {
  kind: 'miniprogram'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  appName?: string | null
  appIconUrl?: string | null
  appThumbMd5?: string | null
  appThumbUrl?: string | null
  linkTitle?: string | null
}

export interface OtherMessage {
  kind: 'other'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface PatMessage {
  kind: 'pat'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface QuoteMessage {
  kind: 'quote'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  quoteSender?: string | null
  quoteText?: string | null
}

export interface RedPacketMessage {
  kind: 'redpacket'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  redPacketGreeting?: string | null
  redPacketLabel?: string | null
  payStatus?: string | null
}

export interface RevokeMessage {
  kind: 'revoke'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  revokeOfServerId?: number | null
  revokeOriginal?: string | null
}

export interface SolitaireMessage {
  kind: 'solitaire'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface StickerMessage {
  kind: 'sticker'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  appThumbMd5?: string | null
  appThumbUrl?: string | null
}

export interface SystemMessage {
  kind: 'system'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface TextMessage {
  kind: 'text'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export interface TransferMessage {
  kind: 'transfer'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  payAmount?: string | null
  payStatus?: string | null
}

export interface VideoMessage {
  kind: 'video'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  videoMd5?: string | null
}

export interface VoiceMessage {
  kind: 'voice'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  voiceSeconds?: number | null
}

export interface VoipMessage {
  kind: 'voip'
  localId: number
  serverId: number | null
  createTime: number
  sortSeq: number
  isSend: boolean
  sender: string | null
  content: string
  senderDisplayName?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
}

export type Message =
  | CardMessage
  | ChannelsMessage
  | ChannelsLiveMessage
  | ChatRecordMessage
  | EmojiMessage
  | FileMessage
  | ImageMessage
  | LinkMessage
  | LocationMessage
  | MiniProgramMessage
  | OtherMessage
  | PatMessage
  | QuoteMessage
  | RedPacketMessage
  | RevokeMessage
  | SolitaireMessage
  | StickerMessage
  | SystemMessage
  | TextMessage
  | TransferMessage
  | VideoMessage
  | VoiceMessage
  | VoipMessage


export interface MessagePage {
  messages: (Message)[]
  nextBefore: number | null
}

export interface Profile {
  wxid: string
  nickname?: string | null
  alias?: string | null
  description?: string | null
  avatarMd5?: string | null
}

export interface Contact {
  username: string
  displayName: string
  localType: number | null
  avatarMd5: string | null
  remark?: string | null
  nickname?: string | null
  alias?: string | null
  description?: string | null
  pinyin?: string | null
}

export interface MomentMedia {
  url: string
  thumb: string | null
  key: string | null
  token: string | null
  kind: string
}

export interface MomentAuthor {
  username: string
  displayName: string
  avatarMd5?: string | null
  postCount?: number
  latestTime?: number
}

export interface MomentLike {
  nickname: string
  userName: string
}

export interface MomentComment {
  id: string
  nickname: string
  userName: string
  content: string
  createTime: number | null
  refCommentId: string | null
  refNickname: string | null
}

export interface MomentLocation {
  name: string
  latitude: number
  longitude: number
}

export interface Moment {
  tid: number
  createTime: number
  userName: string
  nickname: string | null
  avatarMd5: string | null
  text: string | null
  urls: (string)[]
  media: (MomentMedia)[]
  likes: (MomentLike)[]
  comments: (MomentComment)[]
  location: MomentLocation | null
}

