import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'
import type {
  Account,
  Contact,
  Message,
  MessagePage,
  Moment,
  MomentAuthor,
  MomentComment,
  MomentLike,
  MomentLocation,
  MomentMedia,
  Profile,
  Session,
} from './types'

type FieldNames<T> = Array<keyof T & string>

const contract = JSON.parse(
  readFileSync(fileURLToPath(new URL('./contract.json', import.meta.url)), 'utf-8'),
) as Record<string, string[]>

// 字段名带 TS 类型约束：写错字段名会被 tsc 拒绝
const fields: Record<string, string[]> = {
  AccountInfo: ['avatarMd5', 'hasKeys', 'nickname', 'sessionCount', 'wxid'] satisfies FieldNames<Account>,
  SessionDto: ['avatarMd5', 'category', 'displayName', 'draft', 'lastMsgType', 'lastSenderDisplayName', 'lastTimestamp', 'sortTimestamp', 'summary', 'type', 'unreadCount', 'username'] satisfies FieldNames<Session>,
  MessageDto: ['appIconUrl', 'appName', 'appThumbMd5', 'appThumbUrl', 'appType', 'cardNickname', 'cardUsername', 'content', 'createTime', 'fileExt', 'fileSize', 'fileSource', 'finderAvatar', 'finderCoverUrl', 'finderDesc', 'finderDuration', 'finderNickname', 'imageMd5', 'isRevoke', 'isSend', 'kind', 'linkDesc', 'linkSource', 'linkTitle', 'linkUrl', 'localId', 'localType', 'locationLat', 'locationLng', 'locationName', 'payAmount', 'payStatus', 'quoteSender', 'quoteText', 'redPacketGreeting', 'redPacketLabel', 'revokeOfServerId', 'revokeOriginal', 'sender', 'senderDisplayName', 'serverId', 'sessionDisplayName', 'sessionUsername', 'sortSeq', 'systemText', 'videoMd5', 'voiceSeconds'] satisfies FieldNames<Message>,
  MessagePage: ['messages', 'nextBefore'] satisfies FieldNames<MessagePage>,
  ProfileDto: ['alias', 'avatarMd5', 'description', 'nickname', 'wxid'] satisfies FieldNames<Profile>,
  ContactDto: ['alias', 'avatarMd5', 'description', 'displayName', 'localType', 'nickname', 'pinyin', 'remark', 'username'] satisfies FieldNames<Contact>,
  MomentMediaDto: ['key', 'kind', 'thumb', 'token', 'url'] satisfies FieldNames<MomentMedia>,
  MomentAuthorDto: ['avatarMd5', 'displayName', 'latestTime', 'postCount', 'username'] satisfies FieldNames<MomentAuthor>,
  MomentLikeDto: ['nickname', 'userName'] satisfies FieldNames<MomentLike>,
  MomentCommentDto: ['content', 'createTime', 'id', 'nickname', 'refCommentId', 'refNickname', 'userName'] satisfies FieldNames<MomentComment>,
  MomentLocationDto: ['latitude', 'longitude', 'name'] satisfies FieldNames<MomentLocation>,
  MomentDto: ['avatarMd5', 'comments', 'createTime', 'likes', 'location', 'media', 'nickname', 'text', 'tid', 'urls', 'userName'] satisfies FieldNames<Moment>,
}

describe('contract fixture ↔ TS 类型', () => {
  it('DTO 字段集合与前端类型一致', () => {
    for (const [name, expected] of Object.entries(fields)) {
      const actual = contract[name]
      expect(actual, `fixture 缺少 ${name}`).toBeDefined()
      expect([...actual].sort()).toEqual([...expected].sort())
    }
    expect(Object.keys(contract).sort()).toEqual(Object.keys(fields).sort())
  })
})
