#!/usr/bin/env python3
# 验证 libwcs_sqlcipher.so：打开真实微信 message_fts.db，注册 MMFtsTokenizer，查询虚拟表。
#
# 用法：
#   python3 verify-fts.py <fts.db 路径> <64-hex dbKey> [SQL]
# 默认 SQL：SELECT COUNT(*) FROM message_fts_v4_0

import ctypes
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
LIB = os.path.join(HERE, "dist", "linux-x64", "libwcs_sqlcipher.so")
if not os.path.exists(LIB):
    sys.exit("missing " + LIB + " (run build-linux.sh first)")

if len(sys.argv) < 3:
    sys.exit(__doc__ if __doc__ else "usage: verify-fts.py <fts.db> <dbKey-hex> [sql]")

db_path = sys.argv[1]
key = bytes.fromhex(sys.argv[2])
sql = sys.argv[3] if len(sys.argv) > 3 else "SELECT COUNT(*) FROM message_fts_v4_0"

lib = ctypes.CDLL(LIB)
lib.sqlite3_open_v2.argtypes = [ctypes.c_char_p, ctypes.POINTER(ctypes.c_void_p), ctypes.c_int, ctypes.c_char_p]
lib.sqlite3_key.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
lib.sqlite3_prepare_v2.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int,
                                   ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_void_p)]
lib.sqlite3_errmsg.restype = ctypes.c_char_p
lib.sqlite3_column_text.restype = ctypes.c_char_p
lib.wcs_mmfts_register.argtypes = [ctypes.c_void_p]
lib.wcs_mmfts_register.restype = ctypes.c_int

db = ctypes.c_void_p()
rc = lib.sqlite3_open_v2(db_path.encode("utf-8"), ctypes.byref(db), 0x1, None)  # READONLY
if rc:
    sys.exit("open rc=%d %s" % (rc, lib.sqlite3_errmsg(db)))
rc = lib.sqlite3_key(db, key, len(key))
if rc:
    sys.exit("key rc=%d %s" % (rc, lib.sqlite3_errmsg(db)))
rc = lib.wcs_mmfts_register(db)
if rc:
    sys.exit("wcs_mmfts_register rc=%d" % rc)
print("tokenizer registered")

stmt = ctypes.c_void_p()
tail = ctypes.c_void_p()
rc = lib.sqlite3_prepare_v2(db, sql.encode("utf-8"), -1, ctypes.byref(stmt), ctypes.byref(tail))
if rc:
    sys.exit("prepare rc=%d %s" % (rc, lib.sqlite3_errmsg(db)))
rows = 0
while True:
    rc = lib.sqlite3_step(stmt)
    if rc == 100:
        cols = [ (lib.sqlite3_column_text(stmt, i) or b"").decode("utf-8", "replace")
                 for i in range(lib.sqlite3_column_count(stmt)) ]
        print(rows, cols)
        rows += 1
        if rows >= 5:
            break
    elif rc == 101:
        break
    else:
        sys.exit("step rc=%d %s" % (rc, lib.sqlite3_errmsg(db)))
print("ok rows>=%d" % rows)
