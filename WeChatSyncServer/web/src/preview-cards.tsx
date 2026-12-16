import { createRoot } from 'react-dom/client'
import { ChatView } from '@/features/main/ChatView'
import type { Message, Session } from '@/lib/types'
import './index.css'

// 仅用于 `npm run preview:cards` 的视觉验收：mock /messages，固定展示所有原生卡片模板。
const base = 1700000000
let seq = 1

function card(kind: NonNullable<Message['kind']>, extra: Partial<Message> = {}): Message {
  return {
    localId: seq,
    localType: 49,
    createTime: base + seq * 60,
    sortSeq: seq++,
    isSend: false,
    sender: 'filehelper',
    senderDisplayName: '文件传输助手',
    content: '',
    kind,
    isRevoke: false,
    ...extra,
  }
}

const svg =
  (width: number, height: number, body: string) =>
  'data:image/svg+xml;utf8,' +
  encodeURIComponent(`<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}">${body}</svg>`)

const icon = svg(
  60,
  60,
  '<rect width="60" height="60" rx="10" fill="#2f6fed"/><circle cx="30" cy="30" r="16" fill="#f7c948"/><path d="M20 30h20" stroke="#113a9c" stroke-width="5"/>',
)
const poster = svg(
  500,
  400,
  '<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#d8d3cb"/><stop offset="0.5" stop-color="#b9b3a8"/><stop offset="1" stop-color="#6e665c"/></linearGradient></defs><rect width="500" height="400" fill="url(#g)"/><text x="250" y="190" font-size="44" text-anchor="middle" fill="#1d1a14" font-weight="700">燕云十六声</text><text x="250" y="250" font-size="28" text-anchor="middle" fill="#1d1a14">就等你！预约周年版本</text>',
)

const ascending: Message[] = [
  card('text', { content: '普通文本消息示例' }),
  card('transfer', { payAmount: '¥30.00', payStatus: '待你收款' }),
  card('redpacket', { redPacketGreeting: '恭喜发财，大吉大利', redPacketLabel: '微信红包' }),
  card('miniprogram', {
    appName: '网易超级会员中心',
    linkTitle: '破界同行，组队领绕梁之音*3!',
    appIconUrl: icon,
    appThumbUrl: poster,
  }),
  card('file', {
    isSend: true,
    sender: 'wxid_preview',
    linkTitle: '信管黄佳玲 2209120108.doc',
    fileExt: 'doc',
    fileSize: 55296,
    fileSource: '微信电脑版',
  }),
  card('file', {
    isSend: true,
    sender: 'wxid_preview',
    linkTitle: '周佳慧出轨恋陪无缝衔接同时暧昧多人.pdf',
    fileExt: 'pdf',
    fileSize: 26004684,
  }),
  card('link', { appType: 5, linkTitle: '公众号文章标题最多两行', linkDesc: '这里是文章摘要描述', linkSource: '公众号名称' }),
  card('link', {
    appType: 4,
    linkTitle: '视频链接卡片',
    linkDesc: 'UP主：某某',
    appThumbUrl: poster,
    linkSource: '哔哩哔哩',
  }),
  card('link', { appType: 1, linkTitle: '普通文字卡片' }),
  card('solitaire', { linkTitle: '#接龙\n姓名：张三\n1. 张三\n2. 李四' }),
  card('channels', { finderNickname: '燕云十六声', finderDesc: undefined }),
  card('channelslive', {
    linkTitle: '当前版本不支持展示该内容，请升级至最新版本。',
    finderNickname: '我是怡妹公主',
  }),
  card('chatrecord', {
    linkTitle: '群聊的聊天记录',
    linkDesc: '柏柠：一打开小红书发现昨晚好多人被永禁了\n柏柠：[链接] 篇哥篇姐你们赢了\n柏柠：[链接] 燕云有毛毛吧...',
  }),
  card('sticker', { appThumbUrl: poster }),
  card('pat', { systemText: '"就檐" 拍了拍 "贺浩平" 你怎么睡得着的？' }),
  card('voip', { systemText: '对方已取消' }),
  card('system', { systemText: '"张三"邀请"李四"加入了群聊' }),
]

const messages = ascending.slice().reverse()
const session: Session = { username: 'filehelper', displayName: '文件传输助手', type: 1 }

const originalFetch = window.fetch.bind(window)
window.fetch = async (input: RequestInfo | URL, init?: RequestInit) => {
  const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
  if (url.includes('/api/web/wxid_preview/messages')) {
    return new Response(JSON.stringify({ messages, nextBefore: null }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    })
  }
  return originalFetch(input, init)
}

createRoot(document.getElementById('root')!).render(
  <div className="h-screen">
    <ChatView wxid="wxid_preview" session={session} onBack={() => undefined} />
  </div>,
)
