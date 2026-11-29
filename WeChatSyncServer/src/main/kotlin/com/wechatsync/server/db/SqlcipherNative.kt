package com.wechatsync.server.db

import com.sun.jna.Library
import com.sun.jna.Memory
import com.sun.jna.Native
import com.sun.jna.Pointer
import com.sun.jna.ptr.PointerByReference
import java.nio.file.Files
import java.nio.file.Path

/**
 * 原生 SQLCipher 调用失败。
 */
class SqlcipherException(message: String, val code: Int = -1) : RuntimeException("$message code=$code")

/**
 * wcs_sqlcipher 的 JNA 映射（官方 SQLCipher 4.1.0 + FTS5 + MMFtsTokenizer）。
 *
 * 只声明服务器实际用到的 C API；SQL 一律用参数化绑定，禁止字符串拼接用户输入。
 */
internal interface SqlcipherLibrary : Library {
    fun sqlite3_open_v2(filename: Pointer, db: PointerByReference, flags: Int, vfs: Pointer?): Int
    fun sqlite3_close_v2(db: Pointer): Int
    fun sqlite3_key(db: Pointer, key: Pointer, n: Int): Int
    fun sqlite3_busy_timeout(db: Pointer, ms: Int): Int
    fun sqlite3_exec(db: Pointer, sql: Pointer, callback: Pointer?, arg: Pointer?, errmsg: PointerByReference?): Int
    fun sqlite3_prepare_v2(db: Pointer, sql: Pointer, nByte: Int, stmt: PointerByReference, tail: Pointer?): Int
    fun sqlite3_step(stmt: Pointer): Int
    fun sqlite3_finalize(stmt: Pointer): Int
    fun sqlite3_reset(stmt: Pointer): Int
    fun sqlite3_bind_null(stmt: Pointer, index: Int): Int
    fun sqlite3_bind_int64(stmt: Pointer, index: Int, value: Long): Int
    fun sqlite3_bind_double(stmt: Pointer, index: Int, value: Double): Int
    fun sqlite3_bind_text(stmt: Pointer, index: Int, value: Pointer, n: Int, destructor: Pointer): Int
    fun sqlite3_bind_blob(stmt: Pointer, index: Int, value: Pointer, n: Int, destructor: Pointer): Int
    fun sqlite3_column_count(stmt: Pointer): Int
    fun sqlite3_column_name(stmt: Pointer, index: Int): Pointer
    fun sqlite3_column_type(stmt: Pointer, index: Int): Int
    fun sqlite3_column_int64(stmt: Pointer, index: Int): Long
    fun sqlite3_column_double(stmt: Pointer, index: Int): Double
    fun sqlite3_column_text(stmt: Pointer, index: Int): Pointer
    fun sqlite3_column_blob(stmt: Pointer, index: Int): Pointer
    fun sqlite3_column_bytes(stmt: Pointer, index: Int): Int
    fun sqlite3_changes(db: Pointer): Int
    fun sqlite3_errmsg(db: Pointer): Pointer
    fun wcs_mmfts_register(db: Pointer): Int
}

/** 原生库定位、加载与内存工具。 */
internal object SqlcipherNative {
    const val OK = 0
    const val ROW = 100
    const val DONE = 101

    const val SQLITE_OPEN_READONLY = 0x1
    const val SQLITE_OPEN_READWRITE = 0x2
    const val SQLITE_OPEN_CREATE = 0x4

    const val TYPE_INTEGER = 1
    const val TYPE_FLOAT = 2
    const val TYPE_TEXT = 3
    const val TYPE_BLOB = 4
    const val TYPE_NULL = 5

    /** SQLITE_TRANSIENT：让 SQLite 复制绑定数据，调用返回后即可释放 Memory。 */
    val SQLITE_TRANSIENT: Pointer = Pointer(-1)

    val library: SqlcipherLibrary by lazy { Native.load(libraryPath().toString(), SqlcipherLibrary::class.java) }

    /**
     * 定位原生库：
     * 1. 环境变量 WCS_SQLCIPHER_LIB（绝对路径，开发/部署覆盖）；
     * 2. classpath 下 native/<平台>/wcs_sqlcipher.{dll,so}，提取到临时目录后加载。
     */
    private fun libraryPath(): Path {
        System.getenv("WCS_SQLCIPHER_LIB")?.takeIf { it.isNotBlank() }?.let { return Path.of(it) }

        val os = System.getProperty("os.name").lowercase()
        val arch = System.getProperty("os.arch").lowercase()
        val platform = when {
            os.contains("win") -> "win-x64"
            os.contains("linux") -> "linux-x64"
            else -> error("不支持的操作系统: $os")
        }
        require(arch.contains("64")) { "仅支持 64 位: $arch" }
        val name = if (platform == "win-x64") "wcs_sqlcipher.dll" else "libwcs_sqlcipher.so"
        val resource = "/native/$platform/$name"
        val stream = SqlcipherNative::class.java.getResourceAsStream(resource)
            ?: error("缺少原生库资源 $resource（构建见 native/README.md）")
        val bytes = stream.use { it.readBytes() }
        val hash = java.security.MessageDigest.getInstance("SHA-256")
            .digest(bytes)
            .take(8)
            .joinToString("") { "%02x".format(it) }
        val dir = Path.of(System.getProperty("java.io.tmpdir"), "wcs-sqlcipher", platform)
        Files.createDirectories(dir)
        // 按内容哈希命名：同版本复用；不同版本共存，避免覆盖正在被其他进程加载的库
        val target = dir.resolve("$hash-$name")
        if (!Files.exists(target)) {
            Files.write(target, bytes)
        }
        return target
    }

    /** UTF-8 + NUL 的临时缓冲；调用期间必须保持强引用。 */
    fun utf8z(value: String): Memory {
        val bytes = value.toByteArray(Charsets.UTF_8)
        val mem = Memory((bytes.size + 1).toLong())
        mem.write(0, bytes, 0, bytes.size)
        mem.setByte(bytes.size.toLong(), 0)
        return mem
    }

    fun bytes(value: ByteArray): Memory {
        val mem = Memory(maxOf(value.size, 1).toLong())
        if (value.isNotEmpty()) mem.write(0, value, 0, value.size)
        return mem
    }

    fun pointerString(pointer: Pointer): String = pointer.getString(0, "UTF-8")
}
