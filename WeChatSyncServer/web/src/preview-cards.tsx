import { createRoot } from 'react-dom/client'
import { ChatView } from '@/features/main/ChatView'
import { createWechatClient, type Transport } from '@/lib/client'
import { WechatClientProvider } from '@/lib/clientContext'
import type { Message, Session } from '@/lib/generated/contract'
import './index.css'

const baseTime = 1700000000

function base(id: number, sender: string, content: string, isSend = false) {
  return {
    localId: id,
    serverId: null,
    createTime: baseTime + id * 60,
    sortSeq: (baseTime + id * 60) * 1000,
    isSend,
    sender,
    senderDisplayName: sender === 'filehelper' ? '文件传输助手' : '预览用户',
    content,
    sessionUsername: 'filehelper',
    sessionDisplayName: '文件传输助手',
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
  '<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#d8d3cb"/><stop offset="0.5" stop-color="#b9b3a8"/><stop offset="1" stop-color="#8f8a82"/></linearGradient></defs><rect width="500" height="400" fill="url(#g)"/><circle cx="250" cy="200" r="80" fill="#ffffff" fill-opacity="0.18"/>',
)

/** 仅用于 `npm run preview:cards` 的视觉验收：固定展示所有原生卡片模板。 */
const ascending: Message[] = [
  { ...base(1, 'filehelper', '普通文本消息示例'), kind: 'text' },
  { ...base(2, 'filehelper', '微信转账 ¥30.00 待你收款'), kind: 'transfer', payAmount: '¥30.00', payStatus: '待你收款' },
  { ...base(3, 'filehelper', '恭喜发财，大吉大利'), kind: 'redpacket', redPacketGreeting: '恭喜发财，大吉大利', redPacketLabel: '微信红包' },
  {
    ...base(4, 'filehelper', '破界同行，组队领绕梁之音*3!'),
    kind: 'chatrecord',
    linkTitle: '群聊的聊天记录',
    linkDesc: '柏柠：一打开小红书发现昨晚好多人被永禁了\n柏柠：[链接] 篇哥篇姐你们赢了\n柏柠：[链接] 燕云有毛毛吧...',
  },
  {
    ...base(5, 'filehelper', '破界同行，组队领绕梁之音*3!'),
    kind: 'miniprogram',
    appName: '网易超级会员中心',
    linkTitle: '破界同行，组队领绕梁之音*3!',
    appIconUrl: icon,
    appThumbUrl: poster,
  },
  {
    ...base(6, 'wxid_preview', '信管黄佳玲 2209120108.doc', true),
    kind: 'file',
    linkTitle: '信管黄佳玲 2209120108.doc',
    fileExt: 'doc',
    fileSize: 55296,
    fileSource: '微信电脑版',
  },
  {
    ...base(7, 'wxid_preview', '周佳慧出轨恋陪无缝衔接同时暧昧多人.pdf', true),
    kind: 'file',
    linkTitle: '周佳慧出轨恋陪无缝衔接同时暧昧多人.pdf',
    fileExt: 'pdf',
    fileSize: 26004684,
  },
  {
    ...base(8, 'filehelper', '公众号文章标题最多两行'),
    kind: 'link',
    appType: 5,
    linkTitle: '公众号文章标题最多两行',
    linkDesc: '这里是文章摘要描述',
    linkSource: '公众号名称',
  },
  {
    ...base(9, 'filehelper', '视频链接卡片'),
    kind: 'link',
    appType: 4,
    linkTitle: '视频链接卡片',
    linkDesc: 'UP主：某某',
    appThumbUrl: poster,
    linkSource: '哔哩哔哩',
  },
  {
    ...base(10, 'filehelper', '普通文字卡片'),
    kind: 'link',
    appType: 1,
    linkTitle: '普通文字卡片',
  },
  { ...base(11, 'filehelper', '#接龙\n姓名：张三\n1. 张三\n2. 李四'), kind: 'solitaire' },
  { ...base(12, 'filehelper', '燕云十六声'), kind: 'channels', finderNickname: '燕云十六声' },
  {
    ...base(13, 'filehelper', '我是怡妹公主'),
    kind: 'channelslive',
    linkTitle: '当前版本不支持展示该内容，请升级至最新版本。',
    finderNickname: '我是怡妹公主',
  },
  { ...base(14, 'filehelper', '[表情]'), kind: 'sticker', appThumbUrl: poster },
  { ...base(15, 'filehelper', '"就檐" 拍了拍 "贺浩平" 你怎么睡得着的？'), kind: 'pat' },
  { ...base(16, 'filehelper', '对方已取消'), kind: 'voip' },
  { ...base(17, 'filehelper', '"张三"邀请"李四"加入了群聊'), kind: 'system' },
]

const messages = ascending.slice().reverse()
const session: Session = {
  username: 'filehelper',
  displayName: '文件传输助手',
  type: 1,
  summary: null,
  lastTimestamp: null,
  sortTimestamp: null,
  lastMsgType: null,
  unreadCount: null,
  avatarMd5: null,
}

const previewTransport: Transport = {
  async send(path) {
    if (path.includes('/api/web/wxid_preview/messages')) {
      return new Response(JSON.stringify({ messages, nextBefore: null }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    return new Response('', { status: 404 })
  },
}

const client = createWechatClient({ transport: previewTransport })

createRoot(document.getElementById('root')!).render(
  <WechatClientProvider client={client}>
    <div className="h-screen">
      <ChatView wxid="wxid_preview" session={session} onBack={() => undefined} />
    </div>
  </WechatClientProvider>,
)
