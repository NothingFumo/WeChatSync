// MMFtsTokenizer —— 按 `D:\Alpha` 厂商实现重写（fts5 分词器）。
//
// ## 逆向来源（`D:\Alpha\resources\native\wcdb\alpha_sqlcipher_readonly.dll`）
//
// | 成分 | RVA |
// |---|---|
// | 注册点（`fts5_api->xCreateTokenizer`） | `0x18000323b` |
// | `xCreate` | `0x180018440` |
// | `xDelete` | `0x1800185b0` |
// | `xTokenize` | `0x1800185c0` |
// | 字符分类器 | `0x180018120` |
// | 追加码点（UTF-8 编码） | `0x180018290` |
// | 异体字表（2853×4B） | `.rdata 0x1801886d0` |
//
// ## 与开源 WCDB `mmicu` 的区别（不是同一个实现）
//
// - 厂商用 **fts5** 扩展 API（`SELECT fts5(?1)`），开源版是 fts3 `fts3_tokenizer`。
// - 参数白名单 4 个，**只有 2 个生效**：`enable_special_char` → `state[0]`、
//   `enable_num_token` → `state[1]`；`disable_pinyin` / `disable_origin`
//   只做白名单校验、**不改状态**（`xCreate` 只分配 2 字节，这两支都不写）。
// - 因此**没有拼音展开**；CJK 走「异体字归一」，把生僻字映射到代表字再建索引。

#include <sqlite3.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include "fts5.h"
#include "mm_variant_table.h"

// ---------------------------------------------------------------------------
// 字符分类
// ---------------------------------------------------------------------------

enum {
  MM_CLASS_LETTER = 0,  // ASCII 字母
  MM_CLASS_DIGIT = 1,   // ASCII 数字
  MM_CLASS_OTHER = 2,   // ASCII 其它 / UTF-8 2-3 字节（含 CJK 基本区）
  MM_CLASS_PLANE4 = 4,  // UTF-8 4 字节（扩展平面）
};

typedef struct {
  uint32_t codepoint;
  uint32_t length;
  uint32_t klass;
} mm_char_t;

/// 解码一个 UTF-8 字符并分类（逐字重写 `0x180018120`）。
///
/// 返回 1 = 解出一个字符，0 = 输入为空或非法编码
/// （厂商此时让整次 `xTokenize` 以 `SQLITE_ERROR` 结束）。
static int mm_classify(const uint8_t *text, size_t remaining, mm_char_t *out) {
  if (remaining == 0) return 0;
  const uint8_t b = text[0];

  if (b < 0x80) {
    out->codepoint = b;
    out->length = 1;
    if (b >= '0' && b <= '9') {
      out->klass = MM_CLASS_DIGIT;
    } else if ((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z')) {
      out->klass = MM_CLASS_LETTER;
    } else {
      out->klass = MM_CLASS_OTHER;
    }
    return 1;
  }

  // 首字节定长：0xC2..0xDF → 2；0xE0..0xEF → 3；0xF0..0xF4 → 4。
  uint32_t length;
  if ((uint8_t)(b + 0x3e) <= 0x1d) {
    length = 2;
  } else if ((uint8_t)(b + 0x20) <= 0x0f) {
    length = 3;
  } else if ((uint8_t)(b + 0x10) <= 0x04) {
    length = 4;
  } else {
    return 0;
  }
  if (remaining < length) return 0;

  uint32_t cp = (length == 2) ? (uint32_t)(b & 0x1f)
                : (length == 3) ? (uint32_t)(b & 0x0f)
                                : (uint32_t)(b & 0x07);
  for (uint32_t i = 1; i < length; ++i) {
    const uint8_t c = text[i];
    if ((c & 0xc0) != 0x80) return 0;
    cp = (cp << 6) | (uint32_t)(c & 0x3f);
  }

  // 过长编码与代理区校验（与厂商一致）。
  if (length == 2 && cp < 0x80) return 0;
  if (length == 3 && cp < 0x800) return 0;
  if (length == 4 && cp < 0x10000) return 0;
  if (cp > 0xD7FF && (cp - 0xE000) > 0x101FFF) return 0;

  out->codepoint = cp;
  out->length = length;
  out->klass = (length == 4) ? MM_CLASS_PLANE4 : MM_CLASS_OTHER;
  return 1;
}

// ---------------------------------------------------------------------------
// 异体字归一化
// ---------------------------------------------------------------------------

/// 二分查找异体字表（`0x180018822`..`0x180018876`）。
///
/// 命中时返回代表码点；未命中返回 0（调用方保留原码点）。
static uint32_t mm_variant_of(uint32_t codepoint) {
  if (codepoint > 0xFFFF) return 0;
  const uint16_t key = (uint16_t)codepoint;
  size_t low = 0;
  size_t high = MM_VARIANT_TABLE_COUNT;
  while (low < high) {
    const size_t mid = low + (high - low) / 2;
    if (mm_variant_table[mid].codepoint < key) {
      low = mid + 1;
    } else {
      high = mid;
    }
  }
  if (low < MM_VARIANT_TABLE_COUNT && mm_variant_table[low].codepoint == key) {
    return mm_variant_table[low].representative;
  }
  return 0;
}

// ---------------------------------------------------------------------------
// 可增长的 UTF-8 缓冲
// ---------------------------------------------------------------------------

typedef struct {
  char *data;
  size_t length;
  size_t capacity;
} mm_buffer;

static int mm_buffer_reserve(mm_buffer *buf, size_t extra) {
  if (buf->length + extra + 1 <= buf->capacity) return 1;
  size_t next = buf->capacity ? buf->capacity : 64;
  while (next < buf->length + extra + 1) next *= 2;
  char *grown = (char *)sqlite3_realloc(buf->data, (int)next);
  if (!grown) return 0;
  buf->data = grown;
  buf->capacity = next;
  return 1;
}

/// 追加一个码点的 UTF-8 编码（重写 `0x180018290`）。
static void mm_buffer_append_codepoint(mm_buffer *buf, uint32_t cp) {
  char encoded[4];
  size_t n;
  if (cp < 0x80) {
    encoded[0] = (char)cp;
    n = 1;
  } else if (cp < 0x800) {
    encoded[0] = (char)(0xc0 | (cp >> 6));
    encoded[1] = (char)(0x80 | (cp & 0x3f));
    n = 2;
  } else if (cp < 0x10000) {
    encoded[0] = (char)(0xe0 | (cp >> 12));
    encoded[1] = (char)(0x80 | ((cp >> 6) & 0x3f));
    encoded[2] = (char)(0x80 | (cp & 0x3f));
    n = 3;
  } else {
    encoded[0] = (char)(0xf0 | (cp >> 18));
    encoded[1] = (char)(0x80 | ((cp >> 12) & 0x3f));
    encoded[2] = (char)(0x80 | ((cp >> 6) & 0x3f));
    encoded[3] = (char)(0x80 | (cp & 0x3f));
    n = 4;
  }
  if (!mm_buffer_reserve(buf, n)) return;
  memcpy(buf->data + buf->length, encoded, n);
  buf->length += n;
  buf->data[buf->length] = 0;
}

static void mm_buffer_append_bytes(mm_buffer *buf, const char *src, size_t n) {
  if (n == 0 || !mm_buffer_reserve(buf, n)) return;
  memcpy(buf->data + buf->length, src, n);
  buf->length += n;
  buf->data[buf->length] = 0;
}

static void mm_buffer_reset(mm_buffer *buf) {
  buf->length = 0;
  if (buf->data) buf->data[0] = 0;
}

// ---------------------------------------------------------------------------
// tokenizer 状态（与厂商一致：只有 2 字节）
// ---------------------------------------------------------------------------

typedef struct {
  uint8_t enable_special_char;
  uint8_t enable_num_token;
} mm_tokenizer;

// ---------------------------------------------------------------------------
// fts5 钩子
// ---------------------------------------------------------------------------

static int mm_x_create(void *context, const char **az_arg, int n_arg, Fts5Tokenizer **pp_out) {
  (void)context;
  if (!pp_out || n_arg < 0 || (n_arg > 0 && !az_arg)) return SQLITE_MISUSE;
  *pp_out = 0;

  mm_tokenizer *tok = (mm_tokenizer *)sqlite3_malloc((int)sizeof(mm_tokenizer));
  if (!tok) return SQLITE_NOMEM;
  tok->enable_special_char = 0;
  tok->enable_num_token = 0;

  for (int i = 0; i < n_arg; ++i) {
    const char *arg = az_arg[i];
    if (!arg) {
      sqlite3_free(tok);
      return SQLITE_ERROR;
    }
    const size_t n = strlen(arg);
    if (n == 19 && strcmp(arg, "enable_special_char") == 0) {
      tok->enable_special_char = 1;
    } else if (n == 16 && strcmp(arg, "enable_num_token") == 0) {
      tok->enable_num_token = 1;
    } else if (n == 14 &&
               (strcmp(arg, "disable_pinyin") == 0 || strcmp(arg, "disable_origin") == 0)) {
      // 厂商接受但**不改变任何状态**。
    } else {
      sqlite3_free(tok);
      return SQLITE_ERROR;
    }
  }

  *pp_out = (Fts5Tokenizer *)tok;
  return SQLITE_OK;
}

static void mm_x_delete(Fts5Tokenizer *p) { sqlite3_free(p); }

static int mm_x_tokenize(Fts5Tokenizer *p_tokenizer, void *p_ctx, int flags, const char *p_text,
                         int n_text, int (*x_token)(void *, int, const char *, int, int, int)) {
  if (!p_tokenizer) return SQLITE_MISUSE;
  if (n_text < 0) return SQLITE_MISUSE;
  if (n_text > 0 && !p_text) return SQLITE_MISUSE;
  if (!x_token) return SQLITE_MISUSE;
  // FTS5 flags：1=QUERY、2=PREFIX、4=DOCUMENT、8=AUX。
  // 厂商只服务 QUERY/AUX，遇到 PREFIX/DOCUMENT 直接报错；
  // 服务器需要用同一分词规则重建索引，因此额外允许 DOCUMENT(0x04)。
  if (flags & 2) return SQLITE_ERROR;
  if ((flags & 9) == 0 && (flags & 4) == 0) return SQLITE_MISUSE;

  const mm_tokenizer *tok = (const mm_tokenizer *)p_tokenizer;
  const uint8_t *bytes = (const uint8_t *)p_text;
  const size_t total = (size_t)n_text;

  mm_buffer buffer = {0, 0, 0};
  int rc = SQLITE_OK;
  size_t offset = 0;

  while (offset < total) {
    mm_char_t info;
    if (!mm_classify(bytes + offset, total - offset, &info)) {
      rc = SQLITE_ERROR;
      goto done;
    }
    const size_t token_start = offset;
    offset += info.length;

    // `enable_special_char == 0` 时丢弃控制字符与半角标点
    // （厂商 0x18001871e..0x180018771）。
    if (!tok->enable_special_char) {
      if (info.codepoint >= 0x80) {
        // 厂商 0x180018744..0x18001876b 用的是**无符号减法**判区间：
        //   (u32)(cp - 0xFF01) > 0x3D  -> 走正常分支
        // 中文码点（< 0xFF01）相减下溢成大数，因此**必然**走正常分支；
        // 只有落在 0xFF01..0xFF3E 之间、且不属于 0xFF10..0xFF19 / 0xFF21..0xFF3A
        // 的全角标点才会被丢弃。
        const uint32_t cp = info.codepoint;
        if ((uint32_t)(cp - 0xFF01) <= 0x3D) {
          const int pass = ((uint32_t)(cp - 0xFF10) <= 9) || (cp >= 0xFF21 && cp <= 0xFF3A);
          if (!pass) continue;
        }
      } else {
        const int keep = (info.klass == MM_CLASS_LETTER) ||
                         (info.klass == MM_CLASS_DIGIT) ||
                         info.codepoint == 7 || info.codepoint == 8;
        if (!keep) continue;
      }
    }

    // 字母/数字（未开 enable_num_token）合并连续同类字符（0x180018797）。
    if (info.klass == MM_CLASS_LETTER ||
        (info.klass == MM_CLASS_DIGIT && !tok->enable_num_token)) {
      for (;;) {
        if (offset >= total) break;
        mm_char_t next;
        if (!mm_classify(bytes + offset, total - offset, &next)) break;
        if (next.klass != info.klass) break;
        offset += next.length;
      }
    }

    mm_buffer_reset(&buffer);

    if (info.klass == MM_CLASS_OTHER) {
      // CJK：优先用异体字代表码点（0x180018819）。
      const uint32_t representative = mm_variant_of(info.codepoint);
      mm_buffer_append_codepoint(&buffer, representative ? representative : info.codepoint);
    } else {
      // 其余：原样切片，字母转小写（0x1800188b0）。
      mm_buffer_append_bytes(&buffer, p_text + token_start, offset - token_start);
      if (info.klass == MM_CLASS_LETTER) {
        for (size_t i = 0; i < buffer.length; ++i) {
          const unsigned char c = (unsigned char)buffer.data[i];
          if (c >= 'A' && c <= 'Z') buffer.data[i] = (char)(c + 0x20);
        }
      }
    }

    if (buffer.length > 0) {
      const int cb = x_token(p_ctx, 0, buffer.data, (int)buffer.length, (int)token_start,
                             (int)offset);
      if (cb != SQLITE_OK) {
        rc = cb;
        goto done;
      }
    }
  }

done:
  sqlite3_free(buffer.data);
  return rc;
}

// ---------------------------------------------------------------------------
// 注册
// ---------------------------------------------------------------------------

/// `fts5_api->xCreateTokenizer("MMFtsTokenizer", ...)`。
///
/// 返回 0 表示成功（fts5 的返回值语义）。
extern "C" int alpha_mmfts_register(sqlite3 *db) {
  if (!db) return 1;

  fts5_api *api = 0;
  sqlite3_stmt *stmt = 0;
  if (sqlite3_prepare_v2(db, "SELECT fts5(?1)", -1, &stmt, 0) != SQLITE_OK) return 1;
  sqlite3_bind_pointer(stmt, 1, (void *)&api, "fts5_api_ptr", 0);
  sqlite3_step(stmt);
  sqlite3_finalize(stmt);
  if (!api) return 1;
  if (api->iVersion < 2) return 1;

  static fts5_tokenizer tokenizer = {mm_x_create, mm_x_delete, mm_x_tokenize};
  const int rc = api->xCreateTokenizer(api, "MMFtsTokenizer", 0, &tokenizer, 0);
  return rc == 0 ? 0 : 1;
}
