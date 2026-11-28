# 媒体解密纯 Kotlin 实现

V4 头 15 字节(offset 6 aesSize LE / offset 10 xorSize LE)+ AES-128-ECB(imageAesKey 前 16 字节 ASCII)
去 PKCS7 + 原始段 + XOR 段。wxgf(HEVC 封装,签名 `07 08 56 31 08 07`)当前不支持,返回 415。

- **Status**: accepted
  纯 Kotlin(采纳,算法短且稳定)。
- **Consequences**: 微信改版(如新 DAT 版本)需同步更新算法;解密在请求路径执行,小图无感,大图依赖磁盘缓存(`media-cache/`)。
