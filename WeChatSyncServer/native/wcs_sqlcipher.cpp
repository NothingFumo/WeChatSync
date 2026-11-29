// wcs_sqlcipher: 在官方 SQLCipher 4.1.0 基础上导出微信 FTS5 分词器注册入口。
//
// 用法（JNA）：
//   db = sqlite3_open_v2(path, ..., READONLY|READWRITE, NULL)
//   sqlite3_key(db, key32, 32)
//   wcs_mmfts_register(db)   // 之后才能 prepare 含 MMFtsTokenizer 的虚拟表
//
// tokenizer 实现来自 mmfts/mm_fts_tokenizer.cpp。

#include <sqlite3.h>

#if defined(_WIN32)
#define WCS_EXPORT __declspec(dllexport)
#else
#define WCS_EXPORT __attribute__((visibility("default")))
#endif

extern "C" int wcs_mmfts_reg_intern(sqlite3 *db);

extern "C" WCS_EXPORT int wcs_mmfts_register(sqlite3 *db) {
    return wcs_mmfts_reg_intern(db);
}
