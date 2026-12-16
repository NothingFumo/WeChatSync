package com.wechatsync.server

import com.wechatsync.server.web.MessageDto
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.io.File
import kotlin.test.Test
import kotlin.test.assertEquals

/**
 * 锁定 Kotlin `MessageDto` 序列化字段与前端 `contract.json` 的 `MessageDto` 列表一致。
 * 任何一边新增/删除字段而另一边未同步时，此测试直接失败。
 */
class ContractSchemaTest {

    @Test
    fun `MessageDto fields match web contract`() {
        val contractFile = contractFile()
        val json = Json.parseToJsonElement(contractFile.readText())
        val expected = json.jsonObject.getValue("MessageDto").jsonArray
            .map { it.jsonPrimitive.content }
            .sorted()
        val descriptor = MessageDto.serializer().descriptor
        val actual = (0 until descriptor.elementsCount)
            .map { descriptor.getElementName(it) }
            .sorted()
        assertEquals(expected, actual, "MessageDto 字段与 web/src/lib/contract.json 不一致")
    }

    private fun contractFile(): File {
        var dir = File(System.getProperty("user.dir")).absoluteFile
        repeat(6) {
            val direct = File(dir, "web/src/lib/contract.json")
            if (direct.isFile) return direct
            val nested = File(dir, "WeChatSyncServer/web/src/lib/contract.json")
            if (nested.isFile) return nested
            dir = dir.parentFile ?: return@repeat
        }
        error("找不到 web/src/lib/contract.json（user.dir=${System.getProperty("user.dir")}）")
    }
}
