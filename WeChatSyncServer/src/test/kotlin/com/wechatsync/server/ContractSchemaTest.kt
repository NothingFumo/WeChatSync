package com.wechatsync.server

import com.wechatsync.server.web.AccountInfo
import com.wechatsync.server.web.ContactDto
import com.wechatsync.server.web.MessageDto
import com.wechatsync.server.web.MessagePage
import com.wechatsync.server.web.MomentAuthorDto
import com.wechatsync.server.web.MomentCommentDto
import com.wechatsync.server.web.MomentDto
import com.wechatsync.server.web.MomentLikeDto
import com.wechatsync.server.web.MomentLocationDto
import com.wechatsync.server.web.MomentMediaDto
import com.wechatsync.server.web.ProfileDto
import com.wechatsync.server.web.SessionDto
import kotlinx.serialization.KSerializer
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.io.File
import kotlin.test.Test
import kotlin.test.assertTrue

/**
 * 契约测试：服务端 DTO 字段集合必须与 `web/src/lib/contract.json` 一致。
 * 前端 vitest 也读同一份 fixture（字段名带 TS 类型约束），两端任何一侧漂移都会红。
 */
class ContractSchemaTest {

    private fun fields(serializer: KSerializer<*>): Set<String> {
        val d = serializer.descriptor
        return (0 until d.elementsCount).map { d.getElementName(it) }.toSet()
    }

    @Test
    fun `DTO 字段与契约 fixture 一致`() {
        val actual = mapOf(
            "AccountInfo" to fields(AccountInfo.serializer()),
            "SessionDto" to fields(SessionDto.serializer()),
            "MessageDto" to fields(MessageDto.serializer()),
            "MessagePage" to fields(MessagePage.serializer()),
            "ProfileDto" to fields(ProfileDto.serializer()),
            "ContactDto" to fields(ContactDto.serializer()),
            "MomentMediaDto" to fields(MomentMediaDto.serializer()),
            "MomentAuthorDto" to fields(MomentAuthorDto.serializer()),
            "MomentLikeDto" to fields(MomentLikeDto.serializer()),
            "MomentCommentDto" to fields(MomentCommentDto.serializer()),
            "MomentLocationDto" to fields(MomentLocationDto.serializer()),
            "MomentDto" to fields(MomentDto.serializer()),
        )
        val contract = Json.parseToJsonElement(File("web/src/lib/contract.json").readText()).jsonObject
        val expected = contract.mapValues { (_, v) -> v.jsonArray.map { it.jsonPrimitive.content }.toSet() }
        assertTrue(
            expected.keys == actual.keys,
            "契约覆盖的 DTO 集合不一致: fixture 独有=${expected.keys - actual.keys} 代码独有=${actual.keys - expected.keys}",
        )
        for ((name, exp) in expected) {
            val act = actual[name] ?: continue
            assertTrue(exp == act, "$name 字段漂移: fixture 多=${exp - act}; 代码多=${act - exp}")
        }
    }
}
