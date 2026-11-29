# wcs_sqlcipher（服务器原生 SQLCipher）

服务器端使用的自编 SQLCipher，在官方 **SQLCipher 4.1.0** 基础上增加：

- **FTS5**（`--enable-fts5`）；
- **`MMFtsTokenizer`** 注册入口 `wcs_mmfts_register(sqlite3*)`；
- 导出全部 `sqlite3_*`（含 `sqlite3_key`），供 JNA 直接映射。

## 来源与版本

| 项 | 值 |
|---|---|
| SQLCipher | 官方 tag `v4.1.0`（SQLite 3.27.2，SQLCipher 4.1.0 community） |
| 加密参数 | page 4096 / HMAC-SHA512 / KDF 256000 / AES-256-CBC（与微信库一致） |
| `mmfts/` | 移植自 `D:\AWeflows\Alpha-re\native\sqlcipher\third_party\mmfts`（tokenizer 实现与 CJK 异体字表转录自微信 `alpha_sqlcipher` DLL） |
| `mmfts/fts5.h` | 同一来源，保证 tokenizer ABI 与 SQLCipher 4.1.0 的 FTS5 一致 |

## 运行时约定

```
sqlite3_open_v2(path, &db, flags, NULL)
sqlite3_key(db, key32, 32)
wcs_mmfts_register(db)     // 之后才能 prepare 含 MMFtsTokenizer 的虚拟表
```

未调用 `wcs_mmfts_register` 时，打开含 `tokenize='MMFtsTokenizer …'` 的 FTS 库会返回
`no such tokenizer: MMFtsTokenizer`（微信 `sqlcipher.dll` 同样如此）。

## Linux x64 构建（已验证）

```bash
# 1) 解压官方源码
curl -sL -o sqlcipher-4.1.0.tar.gz \
  https://github.com/sqlcipher/sqlcipher/archive/refs/tags/v4.1.0.tar.gz
tar xzf sqlcipher-4.1.0.tar.gz && cd sqlcipher-4.1.0

# 2) 编译静态库（必须 -fPIC；amalgamation 由 tclsh 生成）
./configure --enable-tempstore=yes --enable-fts5 \
  CFLAGS="-DSQLITE_HAS_CODEC -O2 -fPIC"
make -j"$(nproc)" libsqlcipher.la

# 3) 合并 tokenizer + wrapper
SQLCIPHER_SRC="$PWD" /path/to/native/build-linux.sh
```

产物：`dist/linux-x64/libwcs_sqlcipher.so`。

> 不要用 `--disable-amalgamation`：SQLCipher 4.1.0 的 `src/backup.c` 缺少
> `sqlite3PagerGetCodec` 声明，源码树构建会失败；amalgamation 路径可正常编译。

## Windows x64 构建

使用 amalgamation（由 Linux 构建步骤生成 `sqlite3.c`/`sqlite3.h`）+ MSVC：

```bat
cl /nologo /LD /MT /O2 /DSQLITE_HAS_CODEC /DSQLCIPHER_CRYPTO_OPENSSL ^
   /DSQLITE_ENABLE_FTS5 /DSQLITE_TEMP_STORE=2 /DSQLITE_THREADSAFE=1 ^
   /DSQLITE_API=__declspec(dllexport) ^
   sqlite3.c mmfts\mm_fts_tokenizer.cpp wcs_sqlcipher.cpp ^
   /I. /I mmfts /I <wcdb>\tools\prebuild\openssl\windows\win64\include ^
   <wcdb>\tools\prebuild\openssl\windows\win64\libcrypto.lib ^
   ws2_32.lib advapi32.lib user32.lib ^
   /link /OUT:dist\win-x64\wcs_sqlcipher.dll
```

- `libcrypto.lib` 使用 WCDB 预编译的 OpenSSL 1.1.1（win64），避免自行编译 OpenSSL。
- `/MT` 静态 CRT，DLL 不依赖 VC 运行库。
- 产物：`dist/win-x64/wcs_sqlcipher.dll`。

## 产物校验

```bash
sha256sum dist/linux-x64/libwcs_sqlcipher.so
sha256sum dist/win-x64/wcs_sqlcipher.dll
nm -D dist/linux-x64/libwcs_sqlcipher.so | grep -E 'sqlite3_key|wcs_mmfts_register'
```

## MMFtsTokenizer 写入模式

厂商 tokenizer 的 `xTokenize` 只接受 QUERY(0x01)/AUX(0x08)：遇到 DOCUMENT(0x04) 直接返回错误
（微信索引由 WCDB 内部写入，该分词器只服务查询）。服务器需要用同一分词规则**重建索引**，
因此 `mmfts/mm_fts_tokenizer.cpp` 额外允许 DOCUMENT，分词规则与查询一致
（CJK 异体字归一 + 字母合并/小写）；PREFIX(0x02) 仍拒绝。

## 限制

- Linux 产物动态链接系统 `libcrypto.so.3`；部署机需安装 OpenSSL 3。
- tokenizer 为逆向移植实现；与微信 DLL 行为一致性以真实 `message_fts.db` 查询验证（见 `native/verify-fts.py`）。
