package com.wechatsync.server.web

import javax.crypto.Cipher
import javax.crypto.spec.SecretKeySpec

/**
 * 微信 4.x 图片 .dat 解密(纯 Kotlin,算法与 WeFlow JS 回退实现一致):
 *
 * - V3 旧格式:整文件逐字节 XOR imageXorKey;
 * - V4 新格式(文件头签名 `07 08 56 32 08 07`):
 *   15 字节头(offset 6 处 aesSize LE,offset 10 处 xorSize LE)+
 *   payload = [AES-128-ECB(imageAesKey 前 16 字节 ASCII)段][原始段][XOR 段],
 *   AES 段按 16 对齐,PKCS7 去填充。
 *
 * wxgf(HEVC 封装,签名 `07 08 56 31 08 07`)一期不支持,返回 null。
 */
object DatDecryptor {

    private val SIG_V1 = byteArrayOf(0x07, 0x08, 0x56, 0x31, 0x08, 0x07)
    private val SIG_V2 = byteArrayOf(0x07, 0x08, 0x56, 0x32, 0x08, 0x07)

    /** @return 解密后的图片字节;无法识别返回 null */
    fun decrypt(data: ByteArray, xorKey: Int, aesKeyText: String?): ByteArray? {
        if (data.size < 6) return null
        if (startsWith(data, SIG_V1)) return null // wxgf 不支持
        if (startsWith(data, SIG_V2)) {
            return decryptV4(data, xorKey, aesKeyText) ?: decryptV3(data, xorKey)
        }
        return decryptV3(data, xorKey)
    }

    private fun decryptV3(data: ByteArray, xorKey: Int): ByteArray {
        val out = ByteArray(data.size)
        for (i in data.indices) out[i] = (data[i].toInt() xor xorKey).toByte()
        return out
    }

    private fun decryptV4(data: ByteArray, xorKey: Int, aesKeyText: String?): ByteArray? {
        if (data.size < 0x0f) return null
        val aesSize = le32(data, 6)
        val xorSize = le32(data, 10)
        if (aesSize < 0 || xorSize < 0) return null
        val remainder = (aesSize % 16 + 16) % 16
        val alignedAes = aesSize + (16 - remainder)
        val payloadStart = 0x0f
        if (alignedAes > data.size - payloadStart) return null

        val aesData = data.copyOfRange(payloadStart, payloadStart + alignedAes)
        val restStart = payloadStart + alignedAes
        val rest = data.copyOfRange(restStart, data.size)
        if (xorSize > rest.size) return null

        val plainAes = if (aesData.isNotEmpty()) {
            val keyText = aesKeyText?.takeIf { it.isNotEmpty() } ?: return null
            val keyBytes = keyText.toByteArray(Charsets.US_ASCII).copyOf(16)
            decryptAesEcbNoPadding(aesData, keyBytes) ?: return null
        } else ByteArray(0)

        val rawLen = rest.size - xorSize
        val raw = rest.copyOfRange(0, rawLen)
        val xor = ByteArray(xorSize)
        for (i in 0 until xorSize) xor[i] = (rest[rawLen + i].toInt() xor xorKey).toByte()

        return plainAes + raw + xor
    }

    private fun decryptAesEcbNoPadding(data: ByteArray, key: ByteArray): ByteArray? {
        return try {
            val cipher = Cipher.getInstance("AES/ECB/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"))
            val plain = cipher.doFinal(data)
            stripPkcs7(plain)
        } catch (_: Exception) {
            null
        }
    }

    private fun stripPkcs7(data: ByteArray): ByteArray? {
        if (data.isEmpty()) return null
        val pad = data[data.size - 1].toInt() and 0xFF
        if (pad <= 0 || pad > 16 || pad > data.size) return null
        for (i in data.size - pad until data.size) {
            if ((data[i].toInt() and 0xFF) != pad) return null
        }
        return data.copyOfRange(0, data.size - pad)
    }

    private fun le32(b: ByteArray, off: Int): Int =
        (b[off].toInt() and 0xFF) or
            ((b[off + 1].toInt() and 0xFF) shl 8) or
            ((b[off + 2].toInt() and 0xFF) shl 16) or
            ((b[off + 3].toInt() and 0xFF) shl 24)

    private fun startsWith(data: ByteArray, sig: ByteArray): Boolean {
        for (i in sig.indices) if (data[i] != sig[i]) return false
        return true
    }
}
