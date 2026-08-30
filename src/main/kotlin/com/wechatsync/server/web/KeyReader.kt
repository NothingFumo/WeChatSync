package com.wechatsync.server.web

import com.wechatsync.server.storage.StorageLayout
import java.nio.file.Files
import java.nio.file.Path

/** 账号密钥(最新版本) */
data class AccountKeys(
    val wxid: String,
    val dbKey: String?,
    val imageXorKey: Int?,
    val imageAesKey: String?,
    val dataPath: String?,
)

/**
 * 从 keys/<wxid>/<时间戳>.txt 读取最新版本密钥。
 * 文件格式与 read_weixin_key 输出同构:每行 "字段:值"。
 */
class KeyReader(private val layout: StorageLayout) {

    fun latest(wxid: String): AccountKeys? {
        val dir = layout.keysDir(wxid)
        if (!Files.isDirectory(dir)) return null
        val files = runCatching {
            Files.list(dir).use { s ->
                s.filter { it.fileName.toString().endsWith(".txt") }
                    .sorted(Comparator.comparingLong { it.toFile().lastModified() })
                    .toList()
            }
        }.getOrNull().orEmpty()
        if (files.isEmpty()) return null
        return parse(files.last(), wxid)
    }

    private fun parse(file: Path, wxid: String): AccountKeys? {
        val text = runCatching { Files.readString(file) }.getOrNull() ?: return null
        var dbKey: String? = null
        var xorKey: Int? = null
        var aesKey: String? = null
        var dataPath: String? = null
        for (line in text.lines()) {
            val idx = line.indexOf(':')
            if (idx <= 0) continue
            val k = line.substring(0, idx).trim().lowercase()
            val v = line.substring(idx + 1).trim()
            when (k) {
                "dbkey" -> dbKey = v
                "imagexorkey" -> xorKey = v.removePrefix("0x").removePrefix("0X").toIntOrNull(16) ?: v.toIntOrNull()
                "imageaeskey" -> aesKey = v
                "datapath" -> dataPath = v
            }
        }
        return AccountKeys(wxid, dbKey, xorKey, aesKey, dataPath)
    }
}
