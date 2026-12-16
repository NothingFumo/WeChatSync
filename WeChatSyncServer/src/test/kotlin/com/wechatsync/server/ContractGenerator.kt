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
import java.io.File
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerialName
import kotlinx.serialization.descriptors.PolymorphicKind
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.descriptors.StructureKind
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put

private data class DtoSpec(
    val dtoName: String,
    val tsName: String,
    val descriptor: SerialDescriptor,
)

private val DTO_SPECS = listOf(
    DtoSpec("AccountInfo", "Account", AccountInfo.serializer().descriptor),
    DtoSpec("SessionDto", "Session", SessionDto.serializer().descriptor),
    DtoSpec("MessageDto", "Message", MessageDto.serializer().descriptor),
    DtoSpec("MessagePage", "MessagePage", MessagePage.serializer().descriptor),
    DtoSpec("ProfileDto", "Profile", ProfileDto.serializer().descriptor),
    DtoSpec("ContactDto", "Contact", ContactDto.serializer().descriptor),
    DtoSpec("MomentMediaDto", "MomentMedia", MomentMediaDto.serializer().descriptor),
    DtoSpec("MomentAuthorDto", "MomentAuthor", MomentAuthorDto.serializer().descriptor),
    DtoSpec("MomentLikeDto", "MomentLike", MomentLikeDto.serializer().descriptor),
    DtoSpec("MomentCommentDto", "MomentComment", MomentCommentDto.serializer().descriptor),
    DtoSpec("MomentLocationDto", "MomentLocation", MomentLocationDto.serializer().descriptor),
    DtoSpec("MomentDto", "Moment", MomentDto.serializer().descriptor),
)

private fun serialNameOf(descriptor: SerialDescriptor): String = descriptor.serialName.removeSuffix("?")

private val TS_NAMES = DTO_SPECS.associate { serialNameOf(it.descriptor) to it.tsName }

private fun renderType(descriptor: SerialDescriptor): String = when (val kind = descriptor.kind) {
    PrimitiveKind.STRING -> "string"
    PrimitiveKind.INT, PrimitiveKind.LONG, PrimitiveKind.FLOAT, PrimitiveKind.DOUBLE,
    PrimitiveKind.SHORT, PrimitiveKind.BYTE -> "number"
    PrimitiveKind.BOOLEAN -> "boolean"
    StructureKind.LIST -> {
        val element = descriptor.getElementDescriptor(0)
        val inner = renderType(element) + if (element.isNullable) " | null" else ""
        "($inner)[]"
    }
    StructureKind.CLASS, StructureKind.OBJECT, PolymorphicKind.SEALED, PolymorphicKind.OPEN ->
        TS_NAMES[serialNameOf(descriptor)]
            ?: error("未登记的 wire DTO 类型: ${descriptor.serialName}")
    else -> error("暂不支持的 serializer 类型 ${descriptor.serialName}: ${kind}")
}

private fun renderInterface(spec: DtoSpec): String {
    val descriptor = spec.descriptor
    val lines = buildList {
        add("export interface ${spec.tsName} {")
        for (index in 0 until descriptor.elementsCount) {
            val name = descriptor.getElementName(index)
            val element = descriptor.getElementDescriptor(index)
            val optional = if (descriptor.isElementOptional(index)) "?" else ""
            val type = renderType(element) + if (element.isNullable) " | null" else ""
            add("  $name$optional: $type")
        }
        add("}")
    }
    return lines.joinToString("\n")
}

private fun companionSerializer(clazz: Class<*>): KSerializer<*> {
    val companion = clazz.getField("Companion").get(null)
    return companion.javaClass.getMethod("serializer").invoke(companion) as KSerializer<*>
}

private data class UnionVariant(
    val serialName: String,
    val interfaceName: String,
    val descriptor: SerialDescriptor,
)

private fun messageVariants(): List<UnionVariant> {
    val subclasses = MessageDto::class.java.permittedSubclasses?.toList()
        ?: error("MessageDto 必须是 sealed class")
    return subclasses.map { clazz ->
        val serialName = clazz.getAnnotation(SerialName::class.java)?.value
            ?: error("缺少 @SerialName: ${clazz.name}")
        val descriptor = companionSerializer(clazz).descriptor
        UnionVariant(serialName, clazz.simpleName.removeSuffix("Dto"), descriptor)
    }.sortedBy { it.serialName }
}

private fun renderMessageUnion(): String = buildString {
    val variants = messageVariants()
    for (variant in variants) {
        appendLine("export interface ${variant.interfaceName} {")
        appendLine("  kind: '${variant.serialName}'")
        val descriptor = variant.descriptor
        for (index in 0 until descriptor.elementsCount) {
            val name = descriptor.getElementName(index)
            if (name == "kind") continue
            val element = descriptor.getElementDescriptor(index)
            val optional = if (descriptor.isElementOptional(index)) "?" else ""
            val type = renderType(element) + if (element.isNullable) " | null" else ""
            appendLine("  $name$optional: $type")
        }
        appendLine("}")
        appendLine()
    }
    appendLine("export type Message =")
    appendLine(variants.joinToString("\n") { "  | ${it.interfaceName}" })
}

private fun generateContractFixture(): String {
    val root = buildJsonObject {
        for (spec in DTO_SPECS) {
            if (spec.dtoName == "MessageDto") {
                put(spec.dtoName, buildJsonObject {
                    put("kind", JsonPrimitive("union"))
                    put("variants", buildJsonObject {
                        for (variant in messageVariants()) {
                            val fields = (0 until variant.descriptor.elementsCount)
                                .map { variant.descriptor.getElementName(it) }
                                .plus("kind")
                                .distinct()
                                .sorted()
                            put(variant.serialName, buildJsonArray {
                                fields.forEach { add(JsonPrimitive(it)) }
                            })
                        }
                    })
                })
                continue
            }
            val descriptor = spec.descriptor
            val fields = (0 until descriptor.elementsCount)
                .map { descriptor.getElementName(it) }
                .sorted()
            put(spec.dtoName, buildJsonArray {
                fields.forEach { add(JsonPrimitive(it)) }
            })
        }
    }
    return Json { prettyPrint = true }.encodeToString(JsonObject.serializer(), root) + "\n"
}

private fun generateContractTs(): String {
    val imports = """
// 本文件由 Gradle 任务 generateWebContract 从 Kotlin serializer 自动生成，请勿手改。
""".trimIndent()
    return buildString {
        appendLine(imports)
        appendLine()
        for (spec in DTO_SPECS) {
            if (spec.dtoName == "MessageDto") {
                appendLine(renderMessageUnion())
            } else {
                appendLine(renderInterface(spec))
            }
            appendLine()
        }
    }
}

fun main(args: Array<String>) {
    val outPath = args.indexOf("--out").takeIf { it >= 0 }?.let { args.getOrNull(it + 1) }
        ?: error("缺少 --out 参数")
    val checkOnly = "--check" in args
    val outDir = File(outPath).absoluteFile

    val generated = mapOf(
        "contract.ts" to generateContractTs(),
        "contract.json" to generateContractFixture(),
    )

    if (checkOnly) {
        var stale = false
        for ((name, content) in generated) {
            val file = File(outDir, name)
            val actual = if (file.isFile) file.readText() else null
            if (actual != content) {
                stale = true
                System.err.println("合同产物已过期，请运行 gradlew generateWebContract: ${file.path}")
            }
        }
        if (stale) {
            kotlin.system.exitProcess(1)
        }
        println("合同产物与 Kotlin serializer 一致")
        return
    }

    outDir.mkdirs()
    for ((name, content) in generated) {
        File(outDir, name).writeText(content)
    }
    println("已生成合同产物: ${outDir.path}")
}
