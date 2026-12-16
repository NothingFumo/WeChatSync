plugins {
    kotlin("jvm") version "2.3.0"
    kotlin("plugin.serialization") version "2.3.0"
    application
}

group = "com.wechatsync"
version = "0.1.0"

repositories {
    mavenCentral()
}

val ktorVersion = "3.2.3"

dependencies {
    implementation("io.ktor:ktor-server-core:$ktorVersion")
    implementation("io.ktor:ktor-server-netty:$ktorVersion")
    implementation("io.ktor:ktor-server-content-negotiation:$ktorVersion")
    implementation("io.ktor:ktor-serialization-kotlinx-json:$ktorVersion")
    implementation("io.ktor:ktor-server-auth:$ktorVersion")
    implementation("io.ktor:ktor-server-call-logging:$ktorVersion")
    implementation("io.ktor:ktor-server-status-pages:$ktorVersion")
    implementation("org.xerial:sqlite-jdbc:3.49.1.0")
    implementation("net.java.dev.jna:jna:5.14.0")
    implementation("com.github.luben:zstd-jni:1.5.7-4")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.9.0")
    implementation("ch.qos.logback:logback-classic:1.5.18")

    testImplementation(kotlin("test"))
    testImplementation("io.ktor:ktor-server-test-host:$ktorVersion")
}

kotlin {
    jvmToolchain(21)
}

application {
    mainClass.set("com.wechatsync.server.ApplicationKt")
}

 val contractOutputDir = layout.projectDirectory.dir("web/src/lib/generated")

val generateWebContract by tasks.registering(JavaExec::class) {
    group = "contract"
    description = "从 Kotlin serializer 生成前端 wire DTO 类型与 contract.json"
    dependsOn(tasks.testClasses)
    classpath = sourceSets["test"].runtimeClasspath
    mainClass.set("com.wechatsync.server.ContractGeneratorKt")
    args("--out", contractOutputDir.asFile.absolutePath)
}

val verifyWebContract by tasks.registering(JavaExec::class) {
    group = "contract"
    description = "校验前端合同产物与 Kotlin serializer 一致"
    dependsOn(tasks.testClasses)
    classpath = sourceSets["test"].runtimeClasspath
    mainClass.set("com.wechatsync.server.ContractGeneratorKt")
    args("--out", contractOutputDir.asFile.absolutePath, "--check")
}

tasks.test {
    testLogging {
        showStandardStreams = true
    }
}

tasks.named("test") {
    dependsOn(verifyWebContract)
}