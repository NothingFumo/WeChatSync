package com.wechatsync.server

import com.wechatsync.server.web.HttpSnsMediaFetcher
import com.wechatsync.server.web.SnsMediaResult
import java.nio.file.Files
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

/**
 * 朋友圈媒体白名单属于范围：非 https / 非腾讯域名必须直接拒绝，不发起网络请求。
 */
class SnsMediaTest {
    private val fetcher = HttpSnsMediaFetcher(Files.createTempDirectory("wcs-sns-media"))

    @Test
    fun `非 https 或非法 URL 返回 InvalidUrl`() {
        assertEquals(SnsMediaResult.InvalidUrl, fetcher.fetch(""))
        assertEquals(SnsMediaResult.InvalidUrl, fetcher.fetch("not a url"))
        assertEquals(SnsMediaResult.InvalidUrl, fetcher.fetch("http://qq.com/a"))
        assertEquals(SnsMediaResult.InvalidUrl, fetcher.fetch("https://evil.com/a"))
        assertEquals(SnsMediaResult.InvalidUrl, fetcher.fetch("https://qq.com.evil.com/a"))
    }

    @Test
    fun `白名单只允许腾讯内容域`() {
        assertTrue(HttpSnsMediaFetcher.isAllowedHost("qq.com"))
        assertTrue(HttpSnsMediaFetcher.isAllowedHost("mmbiz.qpic.cn"))
        assertTrue(HttpSnsMediaFetcher.isAllowedHost("weixin.qq.com"))
        assertFalse(HttpSnsMediaFetcher.isAllowedHost("evil.com"))
        assertFalse(HttpSnsMediaFetcher.isAllowedHost("qq.com.evil.com"))
        assertFalse(HttpSnsMediaFetcher.isAllowedHost(null))
    }
}
