#!/usr/bin/env bash
# 构建 Linux x64 的 libwcs_sqlcipher.so。
#
# 前置：
#   - 已解压官方 SQLCipher 4.1.0 源码到 $SQLCIPHER_SRC（默认 /tmp/sqlcipher-4.1.0）
#   - 已在该目录执行：
#       ./configure --enable-tempstore=yes --enable-fts5 \
#                   CFLAGS="-DSQLITE_HAS_CODEC -O2 -fPIC"
#       make -j"$(nproc)" libsqlcipher.la
#   - 系统已安装 g++、libssl-dev
#
# 产物：dist/linux-x64/libwcs_sqlcipher.so
# 导出：全部 sqlite3_* + wcs_mmfts_register

set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SQLCIPHER_SRC="${SQLCIPHER_SRC:-/tmp/sqlcipher-4.1.0}"
OUT="$HERE/dist/linux-x64"
BUILD="$HERE/.build/linux-x64"

if [ ! -f "$SQLCIPHER_SRC/.libs/libsqlcipher.a" ]; then
    echo "缺少 $SQLCIPHER_SRC/.libs/libsqlcipher.a" >&2
    echo "请先按脚本头部说明编译 SQLCipher 静态库。" >&2
    exit 1
fi

mkdir -p "$OUT" "$BUILD"

g++ -fPIC -O2 -I"$SQLCIPHER_SRC/ext/fts5" -I"$HERE/mmfts" \
    -c "$HERE/mmfts/mm_fts_tokenizer.cpp" -o "$BUILD/mm_fts_tokenizer.o"

g++ -fPIC -O2 -I"$SQLCIPHER_SRC/ext/fts5" \
    -c "$HERE/wcs_sqlcipher.cpp" -o "$BUILD/wcs_sqlcipher.o"

g++ -shared -o "$OUT/libwcs_sqlcipher.so" \
    -Wl,--whole-archive "$SQLCIPHER_SRC/.libs/libsqlcipher.a" -Wl,--no-whole-archive \
    "$BUILD/mm_fts_tokenizer.o" "$BUILD/wcs_sqlcipher.o" \
    -lcrypto -lpthread -ldl

echo "built: $OUT/libwcs_sqlcipher.so"
nm -D "$OUT/libwcs_sqlcipher.so" | grep -E ' T (sqlite3_key|sqlite3_open_v2|wcs_mmfts_register)$'
