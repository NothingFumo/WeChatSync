// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { WechatClientProvider } from '@/lib/clientContext'
import { createWechatClient, type Transport } from '@/lib/client'
import type { FileMessage, Message, Session, SystemMessage, TextMessage } from '@/lib/generated/contract'
import { MessageRows } from './messageRender'

const transport: Transport = {
  send: () => Promise.resolve(new Response('[]', { status: 200 })),
}
const client = createWechatClient({ transport })

const session: Session = {
  username: 'sess_1',
  displayName: '测试会话',
  type: 0,
  summary: null,
  lastTimestamp: null,
  sortTimestamp: 0,
  lastMsgType: null,
  unreadCount: 0,
  avatarMd5: null,
}

function text(sortSeq: number, content: string): TextMessage {
  return {
    kind: 'text',
    localId: sortSeq,
    serverId: sortSeq,
    createTime: 1_700_000_000 + sortSeq * 60,
    sortSeq,
    isSend: false,
    sender: 'wxid_peer',
    content,
  }
}

function file(sortSeq: number, title: string): FileMessage {
  return {
    kind: 'file',
    localId: sortSeq,
    serverId: sortSeq,
    createTime: 1_700_000_000 + sortSeq * 60,
    sortSeq,
    isSend: false,
    sender: 'wxid_peer',
    content: title,
    linkTitle: title,
    fileSize: 2048,
    fileExt: 'pdf',
    fileSource: '文件传输',
  }
}

function system(sortSeq: number, content: string): SystemMessage {
  return {
    kind: 'system',
    localId: sortSeq,
    serverId: sortSeq,
    createTime: 1_700_000_000 + sortSeq * 60,
    sortSeq,
    isSend: false,
    sender: null,
    content,
  }
}

function renderRows(messages: Message[], props: Partial<Parameters<typeof MessageRows>[0]> = {}) {
  return render(
    <WechatClientProvider client={client}>
      <MessageRows messages={messages} wxid="wxid_main" session={session} {...props} />
    </WechatClientProvider>,
  )
}

describe('MessageRows 纯展示 module', () => {
  afterEach(cleanup)

  it('渲染文本、文件元数据与居中系统消息', () => {
    renderRows([text(1, '你好'), file(2, 'report.pdf'), system(3, '你撤回了一条消息')], {
      interactive: true,
    })
    expect(screen.getByText('你好')).toBeTruthy()
    expect(screen.getByText('report.pdf')).toBeTruthy()
    expect(screen.getByText('2.0K')).toBeTruthy()
    expect(screen.getByText('文件传输')).toBeTruthy()
    expect(screen.getByText('你撤回了一条消息')).toBeTruthy()
  })

  it('live 搜索结果命中时标记 data-hit 并支持打开上下文', () => {
    const onOpenMessage = vi.fn()
    const { container } = renderRows([text(1, '你好'), file(2, 'report.pdf'), system(3, '系统提示')], {
      query: 'report',
      highlightIndex: 1,
      interactive: true,
      onOpenMessage,
    })
    const hits = container.querySelectorAll('[data-hit="true"]')
    expect(hits).toHaveLength(1)
    fireEvent.click(hits[0] as HTMLElement)
    expect(onOpenMessage).toHaveBeenCalledWith(expect.objectContaining({ kind: 'file', sortSeq: 2 }))
    expect(container.textContent).toContain('report.pdf')
  })

  it('导出模式无交互复制按钮与搜索高亮', () => {
    const { container } = renderRows([text(1, '导出内容'), system(2, '系统提示')], {
      variant: 'mobile',
      eagerImages: true,
      query: '导出',
    })
    expect(container.textContent).toContain('导出内容')
    expect(screen.queryByTitle('复制消息')).toBeNull()
    expect(container.querySelector('[data-hit="true"]')).toBeNull()
  })
})
