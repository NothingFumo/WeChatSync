import { describe, expect, it } from 'vitest'
import { splitHighlight } from './highlight'

describe('splitHighlight', () => {
  it('中文子串命中', () => {
    expect(splitHighlight('张三明天去北京', '明天')).toEqual([
      { text: '张三', hit: false },
      { text: '明天', hit: true },
      { text: '去北京', hit: false },
    ])
  })

  it('大小写不敏感', () => {
    expect(splitHighlight('Hello World', 'world')).toEqual([
      { text: 'Hello ', hit: false },
      { text: 'World', hit: true },
    ])
  })

  it('多个词分别命中', () => {
    expect(splitHighlight('明天去北京看展览', '北京 展览')).toEqual([
      { text: '明天去', hit: false },
      { text: '北京', hit: true },
      { text: '看', hit: false },
      { text: '展览', hit: true },
    ])
  })

  it('长词优先，不被短词拆碎', () => {
    expect(splitHighlight('aa', 'a aa')).toEqual([{ text: 'aa', hit: true }])
  })

  it('特殊字符按字面量处理', () => {
    expect(splitHighlight('价格 100$ (含税)', '$ (')).toEqual([
      { text: '价格 100', hit: false },
      { text: '$', hit: true },
      { text: ' ', hit: false },
      { text: '(', hit: true },
      { text: '含税)', hit: false },
    ])
  })

  it('无搜索词时原样返回', () => {
    expect(splitHighlight('你好', '  ')).toEqual([{ text: '你好', hit: false }])
  })

  it('空文本返回空数组', () => {
    expect(splitHighlight('', '你好')).toEqual([])
  })
})
