import { describe, expect, it } from 'vitest'
import { splitWechatEmoji } from './wechat-emoji'

describe('splitWechatEmoji', () => {
  it('把微信表情别名切成 emoji token 并保留文本顺序', () => {
    const tokens = splitWechatEmoji('你好[微笑]世界')
    expect(tokens.map((token) => token.kind)).toEqual(['text', 'emoji', 'text'])
    expect(tokens[0].text).toBe('你好')
    expect(tokens[1].text).toBe('[微笑]')
    expect(tokens[1].src).toMatch(/wxemoji\/Expression_1@2x\.png$/)
    expect(tokens[2].text).toBe('世界')
  })

  it('普通文本整段原样返回', () => {
    expect(splitWechatEmoji('普通消息')).toEqual([{ kind: 'text', text: '普通消息' }])
  })

  it('空字符串返回空数组', () => {
    expect(splitWechatEmoji('')).toEqual([])
  })
})
