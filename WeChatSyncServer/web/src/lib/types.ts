export type OfficialCategory = 'subscription' | 'service' | null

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
  summary?: string | null
  lastTimestamp?: number | null
  sortTimestamp?: number | null
  lastMsgType?: number | null
  unreadCount?: number | null
  avatarMd5?: string | null
  /** 后端按 biz_info.type 分类：订阅号 / 服务号 */
  category?: OfficialCategory
  lastSenderDisplayName?: string | null
  draft?: string | null
}

export interface Message {
  localId: number
  serverId?: number | null
  localType: number
  createTime: number
  sortSeq: number
  isSend: boolean
  sender?: string | null
  senderDisplayName?: string | null
  content?: string | null
  imageMd5?: string | null
  videoMd5?: string | null
  kind?: 'text' | 'image' | 'voice' | 'video' | 'emoji' | 'location' | 'card' | 'link' | 'file' | 'quote' | 'system' | 'other'
  voiceSeconds?: number | null
  locationName?: string | null
  locationLat?: number | null
  locationLng?: number | null
  cardNickname?: string | null
  cardUsername?: string | null
  linkTitle?: string | null
  linkDesc?: string | null
  linkUrl?: string | null
  quoteSender?: string | null
  quoteText?: string | null
  sessionUsername?: string | null
  sessionDisplayName?: string | null
  isRevoke: boolean
  revokeOfServerId?: number | null
  revokeOriginal?: string | null
}

export interface MessagePage {
  messages: Message[]
  nextBefore: number | null
}

export interface Contact {
  username: string
  displayName: string
  localType?: number | null
  avatarMd5?: string | null
  remark?: string | null
  nickname?: string | null
  alias?: string | null
  description?: string | null
  /** 微信预计算的拼音（全拼 + 首字母，含备注），供拼音搜索。 */
  pinyin?: string | null
}

export interface Profile {
  wxid: string
  nickname?: string | null
  alias?: string | null
  description?: string | null
  avatarMd5?: string | null
}

export interface MomentMedia {
  url: string
  thumb?: string | null
  key?: string | null
  token?: string | null
  kind: 'image' | 'video'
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
  createTime?: number | null
  refCommentId?: string | null
  refNickname?: string | null
}

export interface MomentLocation {
  name: string
  latitude: number
  longitude: number
}

export interface MomentAuthor {
  username: string
  displayName: string
  avatarMd5?: string | null
  postCount: number
  latestTime: number
}

export interface Moment {
  tid: number
  createTime: number
  userName: string
  nickname?: string | null
  avatarMd5?: string | null
  text?: string | null
  urls: string[]
  media?: MomentMedia[]
  likes?: MomentLike[]
  comments?: MomentComment[]
  location?: MomentLocation | null
}

export interface ClientInfo {
  machineId: string
  version?: string
  paused?: boolean
  pending?: number
  fatal?: string | null
  at?: string
  receivedAt?: number
}

export type RevokeMode = 'marker' | 'original' | 'hide'
