package com.wechatsync.server

import com.wechatsync.server.storage.StorageLayout
import com.wechatsync.server.sync.ChunkProgress
import com.wechatsync.server.sync.FileLandingModule
import com.wechatsync.server.sync.FileLandingOutcome
import kotlinx.coroutines.runBlocking
import java.io.ByteArrayOutputStream
import java.nio.file.Files
import java.nio.file.attribute.FileTime
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger
import kotlin.test.Test
import kotlin.test.assertContentEquals
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class FileLandingModuleTest {
    private fun newModule(): Pair<StorageLayout, FileLandingModule> {
        val layout = StorageLayout(Files.createTempDirectory("wcss-landing"))
        return layout to FileLandingModule(layout)
    }

    private fun chunksOf(vararg parts: ByteArray): suspend () -> ByteArray? {
        val index = AtomicInteger(0)
        return { if (index.get() < parts.size) parts[index.getAndIncrement()] else null }
    }

    private fun sha256(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    @Test
    fun landWhole_streamsAndVerifiesSha_andRejectsMismatch() = runBlocking {
        val (layout, module) = newModule()
        val payload = "hello landing module".toByteArray()
        val sha = sha256(payload)
        val read = chunksOf(payload.copyOfRange(0, 5), payload.copyOfRange(5, payload.size))
        val outcome = module.landWhole("wxid_a", "msg/attach/a/1.dat", sha.uppercase(), null, read)

        assertTrue(outcome is FileLandingOutcome.FileCreated, "unexpected: $outcome")
        outcome as FileLandingOutcome.FileCreated
        assertEquals("msg/attach/a/1.dat", outcome.relativePath)
        assertEquals(payload.size.toLong(), outcome.size)
        assertEquals(sha, outcome.sha256)
        val file = layout.mirrorDir("wxid_a").resolve("msg/attach/a/1.dat")
        assertContentEquals(payload, Files.readAllBytes(file))

        val rejected = module.landWhole("wxid_a", "msg/attach/a/2.dat", "0".repeat(64), null, chunksOf(payload))

        assertTrue(rejected is FileLandingOutcome.Rejected)
        assertTrue((rejected as FileLandingOutcome.Rejected).message.contains("SHA-256 校验失败"))
        assertFalse(Files.exists(layout.mirrorDir("wxid_a").resolve("msg/attach/a/2.dat")))
    }

    @Test
    fun landWhole_keepsKeysChannelSeparate_andRejectsTraversal() = runBlocking {
        val (layout, module) = newModule()
        val payload = "dbKey:abc".toByteArray()
        val keyOutcome = module.landWhole("wxid_a", "keys/wxid_a/v1.txt", sha256(payload), null, chunksOf(payload))

        assertTrue(keyOutcome is FileLandingOutcome.FileCreated)
        assertTrue(Files.exists(layout.keysDir("wxid_a").resolve("v1.txt")))
        assertFalse(Files.exists(layout.mirrorDir("wxid_a").resolve("keys/wxid_a/v1.txt")))

        val traversal = module.landWhole("wxid_a", "../evil.txt", "", null, chunksOf(payload))

        assertTrue(traversal is FileLandingOutcome.Rejected)
        assertEquals("非法相对路径", (traversal as FileLandingOutcome.Rejected).message)
        val badAccount = module.landWhole("../evil", "x.txt", "", null, chunksOf(payload))

        assertTrue(badAccount is FileLandingOutcome.Rejected)
    }

    @Test
    fun landChunk_acceptsParts_thenAssemblesOnLastChunk() = runBlocking {
        val (layout, module) = newModule()
        val payload = ByteArray(64) { it.toByte() }
        val sha = sha256(payload)

        val first = module.landChunk(
            "wxid_b", "msg/attach/b/2.dat", sha, null, "upload-1", 0, 2,
            chunksOf(payload.copyOfRange(0, 32)),
        )

        assertTrue(first is FileLandingOutcome.ChunkAccepted)
        assertEquals(listOf(0), (module.receivedChunks("upload-1") as ChunkProgress.Reported).received)

        val second = module.landChunk(
            "wxid_b", "msg/attach/b/2.dat", sha, null, "upload-1", 1, 2,
            chunksOf(payload.copyOfRange(32, 64)),
        )

        assertTrue(second is FileLandingOutcome.FileCreated, "unexpected: $second")
        assertContentEquals(payload, Files.readAllBytes(layout.mirrorDir("wxid_b").resolve("msg/attach/b/2.dat")))
        assertEquals(emptyList(), (module.receivedChunks("upload-1") as ChunkProgress.Reported).received)

        val missing = module.landChunk("wxid_b", "msg/attach/b/3.dat", "", null, "upload-2", 1, 2) {
            null
        }
        assertTrue(missing is FileLandingOutcome.Rejected)
        assertTrue((missing as FileLandingOutcome.Rejected).message.contains("分片缺失 index=0"))
        assertEquals(
            "缺少或非法 X-Upload-Id",
            (module.receivedChunks("../etc/passwd") as ChunkProgress.Rejected).message,
        )
    }

    @Test
    fun landBatch_verifiesSha_extractsToMirror_andRejectsInvalidAccount() = runBlocking {
        val (layout, module) = newModule()
        val tar = buildSingleFileTar("ok.txt", "batch".toByteArray())
        val badSha = module.landBatch("wxid_c", "0".repeat(64), 1, chunksOf(tar))

        assertTrue(badSha is FileLandingOutcome.Rejected)
        assertFalse(Files.exists(layout.mirrorDir("wxid_c").resolve("ok.txt")))

        val ok = module.landBatch("wxid_c", sha256(tar), 1, chunksOf(tar))
        assertTrue(ok is FileLandingOutcome.BatchCreated, "unexpected: $ok")
        assertEquals(1, (ok as FileLandingOutcome.BatchCreated).extracted)
        assertTrue(Files.exists(layout.mirrorDir("wxid_c").resolve("ok.txt")))

        val badAccount = module.landBatch("../evil", "", null) { null }
        assertTrue(badAccount is FileLandingOutcome.Rejected)
    }

    @Test
    fun startupCleanup_removesStaleUploadsAndTempFiles_butKeepsFresh() {
        val (layout, module) = newModule()
        val old = System.currentTimeMillis() - 25 * 60 * 60 * 1000L
        val uploads = layout.dataDir.resolve("uploads")
        val oldUpload = uploads.resolve("old-upload")
        val freshUpload = uploads.resolve("fresh-upload")
        Files.createDirectories(oldUpload)
        Files.createDirectories(freshUpload)
        Files.setLastModifiedTime(oldUpload, FileTime.fromMillis(old))

        val mirror = layout.mirrorDir("wxid_d")
        Files.createDirectories(mirror)
        val oldTemp = mirror.resolve("x.uploading.old")
        val freshTemp = mirror.resolve("x.uploading.fresh")
        Files.write(oldTemp, ByteArray(1))
        Files.write(freshTemp, ByteArray(1))
        Files.setLastModifiedTime(oldTemp, FileTime.fromMillis(old))

        module.startupCleanup()

        assertFalse(Files.exists(oldUpload))
        assertTrue(Files.exists(freshUpload))
        assertFalse(Files.exists(oldTemp))
        assertTrue(Files.exists(freshTemp))
    }

    /** 构造单文件 ustar tar */
    private fun buildSingleFileTar(name: String, content: ByteArray): ByteArray {
        val out = ByteArrayOutputStream()
        val header = ByteArray(512)
        val nameBytes = name.toByteArray(Charsets.UTF_8)
        System.arraycopy(nameBytes, 0, header, 0, nameBytes.size)
        writeOctal(header, 100, 8, 0b110100100)
        writeOctal(header, 108, 8, 0)
        writeOctal(header, 116, 8, 0)
        writeOctal(header, 124, 12, content.size.toLong())
        writeOctal(header, 136, 12, 0)
        header[156] = '0'.code.toByte()
        System.arraycopy("ustar".toByteArray(), 0, header, 257, 5)
        for (i in 148 until 156) header[i] = ' '.code.toByte()
        var sum = 0
        for (b in header) sum += (b.toInt() and 0xFF)
        writeOctal(header, 148, 6, sum.toLong())
        header[154] = 0
        header[155] = ' '.code.toByte()
        out.write(header)
        out.write(content)
        val pad = (512 - content.size % 512) % 512
        if (pad > 0) out.write(ByteArray(pad))
        out.write(ByteArray(1024))
        return out.toByteArray()
    }

    private fun writeOctal(buf: ByteArray, offset: Int, len: Int, value: Long) {
        val s = java.lang.Long.toOctalString(value).padStart(len - 1, '0') + "\u0000"
        val bytes = s.toByteArray(Charsets.ISO_8859_1)
        System.arraycopy(bytes, 0, buf, offset, minOf(bytes.size, len))
    }
}
