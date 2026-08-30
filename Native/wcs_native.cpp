// wcs_native.cpp — WeChatSync 自研 WCDB 桥（C 接口，链接 WCDB.dll）
//
// 背景：WCDB.dll 无 C 导出、WCDB C++ API 无裸 SQL；本桥以 ORM 风格暴露
// WeChatSync 行级同步所需的最小功能集：
//   wcs_open_account / wcs_close_account
//   wcs_list_tables   （sqlite_master 表名 + sql）
//   wcs_read_rows     （列枚举 + rowid 增量 + 排序 + limit）
// 防撤回：WCDB 触发器无法引用 OLD（归档语义不可表达），过渡期由行级
// 实时捕获承担；完整防撤回语义在 sqlcipher 直连方案落地。
//
// 所有 native 访问由全局互斥串行化（wcdb 句柄/连接非线程安全）。

#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>
#include "WCDBCpp.h"
#include <windows.h>

#ifdef __cplusplus
extern "C" {
#endif

// ---------------------------------------------------------------------------
// 上下文
// ---------------------------------------------------------------------------

struct WcsCtx {
    std::string session_db_path;
    std::vector<unsigned char> key_bytes;
    std::unique_ptr<WCDB::Database> session_db;
    // 消息库等按路径懒打开的 Database 缓存（同一 key）
    std::map<std::string, std::unique_ptr<WCDB::Database>> db_cache;
};

static std::mutex g_mutex;
static std::map<int64_t, std::unique_ptr<WcsCtx>> g_ctx;
static int64_t g_next_handle = 1;

static std::vector<unsigned char> hex2bin(const char* hex) {
    std::vector<unsigned char> out;
    if (!hex) return out;
    size_t len = strlen(hex);
    for (size_t i = 0; i + 1 < len; i += 2) {
        unsigned int byte = 0;
        if (sscanf(hex + i, "%2x", &byte) != 1) break;
        out.push_back((unsigned char)byte);
    }
    return out;
}

static std::string json_escape(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if ((unsigned char)c < 0x20) {
                    char buf[8];
                    snprintf(buf, sizeof(buf), "\\u%04x", (unsigned char)c);
                    out += buf;
                } else {
                    out += c;
                }
        }
    }
    return out;
}

// WCDB::Value -> JSON 片段（Text 转义；Blob/其他 -> null）
static std::string value_to_json(const WCDB::Value& v) {
    switch (v.getType()) {
        case WCDB::ColumnType::Integer:
            return std::to_string(v.intValue());
        case WCDB::ColumnType::Float: {
            char buf[48];
            snprintf(buf, sizeof(buf), "%g", v.floatValue());
            return buf;
        }
        case WCDB::ColumnType::Text: {
            WCDB::UnsafeStringView text = v.textValue();
            return "\"" + json_escape(std::string(text.data(), text.length())) + "\"";
        }
        default:
            return "null";
    }
}

static WCDB::Database* resolve_db(WcsCtx* ctx, const char* db_path) {
    if (!db_path || db_path[0] == '\0') {
        return ctx->session_db.get();
    }
    std::string path = db_path;
    // 会话库路径归一化比较
    std::string session_norm = ctx->session_db_path;
    for (char& c : path) if (c == '/') c = '\\';
    for (char& c : session_norm) if (c == '/') c = '\\';
    if (path == session_norm) {
        return ctx->session_db.get();
    }
    auto it = ctx->db_cache.find(path);
    if (it != ctx->db_cache.end()) {
        return it->second.get();
    }
    auto db = std::make_unique<WCDB::Database>(WCDB::UnsafeStringView(path));
    db->setCipherKey(WCDB::UnsafeData(
        (unsigned char*)ctx->key_bytes.data(), ctx->key_bytes.size()));
    WCDB::Database* raw = db.get();
    ctx->db_cache[path] = std::move(db);
    return raw;
}

// ---------------------------------------------------------------------------
// 导出
// ---------------------------------------------------------------------------

int32_t wcs_init(void) {
    return 0;
}

int32_t wcs_shutdown(void) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_ctx.clear();
    return 0;
}

int32_t wcs_open_account(const char* session_db_path, const char* hex_key,
                         int64_t* out_handle) {
    if (!session_db_path || !hex_key || !out_handle) return -1;
    if (hex_key[0] == '\0') return -2;
    auto key_bytes = hex2bin(hex_key);
    if (key_bytes.size() != 32) return -3; /* dbKey 必须是 32 字节 */

    auto ctx = std::make_unique<WcsCtx>();
    ctx->session_db_path = session_db_path;
    ctx->key_bytes = key_bytes;
    ctx->session_db = std::make_unique<WCDB::Database>(
        WCDB::UnsafeStringView(session_db_path));
    ctx->session_db->setCipherKey(WCDB::UnsafeData(
        (unsigned char*)ctx->key_bytes.data(), ctx->key_bytes.size()));

    // 尽早失败：探测 session 库可读（加密参数不符时此处报错）
    {
        WCDB::Handle h = ctx->session_db->getHandle();
        auto names = h.selectOneColumn(WCDB::ResultColumn(WCDB::Column("name")),
                                       "sqlite_master");
        if (!names.hasValue()) return -4;
    }

    std::lock_guard<std::mutex> lock(g_mutex);
    int64_t handle = g_next_handle++;
    g_ctx[handle] = std::move(ctx);
    *out_handle = handle;
    return 0;
}

int32_t wcs_close_account(int64_t handle) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_ctx.erase(handle);
    return 0;
}

int32_t wcs_list_tables(int64_t handle, const char* db_path, char** out_json) {
    if (!out_json) return -1;
    *out_json = nullptr;
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_ctx.find(handle);
    if (it == g_ctx.end()) return -2;
    WCDB::Database* db = resolve_db(it->second.get(), db_path);
    if (!db) return -3;

    WCDB::Handle h = db->getHandle();
    auto rows = h.selectAllRow(
        {WCDB::ResultColumn(WCDB::Column("name")),
         WCDB::ResultColumn(WCDB::Column("sql"))},
        "sqlite_master");
    if (!rows.hasValue()) {
        *out_json = strdup("[]");
        return 0;
    }
    std::string json = "[";
    bool first = true;
    for (auto& row : rows.value()) {
        if (!first) json += ",";
        first = false;
        json += "{\"name\":";
        if (row.size() > 0 && row[0].getType() == WCDB::ColumnType::Text) {
            json += value_to_json(row[0]);
        } else {
            json += "null";
        }
        json += ",\"sql\":";
        if (row.size() > 1 && row[1].getType() == WCDB::ColumnType::Text) {
            json += value_to_json(row[1]);
        } else {
            json += "null";
        }
        json += "}";
    }
    json += "]";
    *out_json = strdup(json.c_str());
    return 0;
}

int32_t wcs_read_rows(int64_t handle, const char* db_path, const char* table,
                      int64_t after_rowid, int32_t limit, char** out_json) {
    if (!out_json || !table) return -1;
    *out_json = nullptr;
    std::lock_guard<std::mutex> lock(g_mutex);
    auto it = g_ctx.find(handle);
    if (it == g_ctx.end()) return -2;
    WCDB::Database* db = resolve_db(it->second.get(), db_path);
    if (!db) return -3;

    WCDB::Handle h = db->getHandle();

    // 动态列名（pragma_table_info 虚拟表）
    std::string escaped;
    for (char c : std::string(table)) {
        escaped += (c == '\'') ? "''" : std::string(1, c);
    }
    std::string pragma = "pragma_table_info('" + escaped + "')";
    auto col_names = h.selectOneColumn(
        WCDB::ResultColumn(WCDB::Column("name")), pragma);
    std::vector<std::string> cols;
    if (col_names.hasValue()) {
        for (auto& v : col_names.value()) {
            WCDB::UnsafeStringView s = v.textValue();
            cols.emplace_back(s.data(), s.length());
        }
    }
    if (cols.empty()) {
        *out_json = strdup("[]");
        return 0;
    }

    // SELECT rowid, <cols...> FROM t WHERE rowid > ? ORDER BY rowid ASC LIMIT ?
    std::vector<WCDB::ResultColumn> result_columns;
    result_columns.push_back(WCDB::ResultColumn(WCDB::Column("rowid")));
    for (auto& c : cols) {
        result_columns.push_back(WCDB::ResultColumn(WCDB::Column(c)));
    }
    WCDB::Expression where =
        WCDB::Column("rowid") > after_rowid;
    WCDB::OrderingTerms orders{
        WCDB::OrderingTerm(WCDB::Column("rowid")).order(WCDB::Syntax::Order::ASC)};
    WCDB::Expression limit_expr;
    if (limit > 0) {
        limit_expr = WCDB::Expression((int64_t)limit);
    }

    auto rows = h.selectAllRow(result_columns, WCDB::UnsafeStringView(table),
                               where, orders, limit_expr);
    if (!rows.hasValue()) {
        *out_json = strdup("[]");
        return 0;
    }

    std::string json = "[";
    bool first = true;
    for (auto& row : rows.value()) {
        if (!first) json += ",";
        first = false;
        json += "{\"rowid\":";
        if (row.size() > 0) {
            json += value_to_json(row[0]);
        } else {
            json += "null";
        }
        for (size_t c = 0; c < cols.size() && c + 1 < row.size(); ++c) {
            json += ",\"" + json_escape(cols[c]) + "\":";
            json += value_to_json(row[c + 1]);
        }
        json += "}";
    }
    json += "]";
    *out_json = strdup(json.c_str());
    return 0;
}

void wcs_free_string(char* str) {
    free(str);
}

#ifdef __cplusplus
}
#endif
