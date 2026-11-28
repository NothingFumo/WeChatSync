# 媒体解密纯 Kotlin 移植(不依赖 WCDB/原生模块)

图片 `.dat` 解密用纯 Kotlin 实现,算法与 WeFlow JS 回退路径一致:V3 整文件 XOR(imageXorKey);
V4 头 15 字节(offset 6 aesSize LE / offset 10 xorSize LE)+ AES-128-ECB(imageAesKey 前 16 字节 ASCII)
去 PKCS7 + 原始段 + XOR 段。wxgf(HEVC 封装,签名 `07 08 56 31 08 07`)一期不支持,返回 415。

- **Status**: accepted
- **Considered Options**: 调 WeFlow 原生 `.node` 模块(平台绑定、跨进程复杂度);WebAssembly 移植(构建链重);
  纯 Kotlin(采纳,算法短且稳定)。
- **Consequences**: 微信改版(如新 DAT 版本)需同步更新算法;解密在请求路径执行,小图无感,大图依赖磁盘缓存(`media-cache/`)。
