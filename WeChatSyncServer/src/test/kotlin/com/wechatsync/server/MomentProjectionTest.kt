package com.wechatsync.server

import com.wechatsync.server.web.MomentProjection
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertTrue

/** 朋友圈投影与 kind 过滤纯 module 测试（不需要 SQLCipher）。 */
class MomentProjectionTest {
    private val second = 1788000000L
    private val tid = (second * 1000L) shl 23

    @Test
    fun textMoment_mapsDtoAndMatchesOnlyText() {
        val content = "<SnsDataItem><TimelineObject><desc>你好</desc></TimelineObject></SnsDataItem>"
        val moment = MomentProjection.toDto(tid, "wxid_friend", content, "备注名", "avatar-md5")

        assertEquals(tid, moment.tid)
        assertEquals(second, moment.createTime)
        assertEquals("备注名", moment.nickname)
        assertEquals("avatar-md5", moment.avatarMd5)
        assertEquals("你好", moment.text)
        assertTrue(moment.media.isEmpty())
        assertTrue(moment.urls.isEmpty())
        assertTrue(MomentProjection.matchesKind(moment, "text"))
        assertFalse(MomentProjection.matchesKind(moment, "image"))
        assertTrue(MomentProjection.matchesKind(moment, null))
        assertTrue(MomentProjection.matchesKind(moment, "all"))
    }

    @Test
    fun imageAndVideoMoments_matchOwnKindOnly() {
        val imageContent =
            """<SnsDataItem><TimelineObject><desc>图</desc><media><url token="tok">https://example.com/a.jpg</url></media></TimelineObject></SnsDataItem>"""
        val image = MomentProjection.toDto(tid, "wxid_friend", imageContent, null, null)
        assertEquals(1, image.media.size)
        assertEquals("image", image.media[0].kind)
        assertEquals("tok", image.media[0].token)
        assertTrue(MomentProjection.matchesKind(image, "image"))
        assertFalse(MomentProjection.matchesKind(image, "text"))
        assertFalse(MomentProjection.matchesKind(image, "video"))

        val videoContent =
            """<SnsDataItem><TimelineObject><desc>视频</desc><media><url>https://snsvideodownload/x.mp4</url></media></TimelineObject></SnsDataItem>"""
        val video = MomentProjection.toDto(tid, "wxid_friend", videoContent, null, null)
        assertEquals("video", video.media.single().kind)
        assertTrue(MomentProjection.matchesKind(video, "video"))
        assertFalse(MomentProjection.matchesKind(video, "image"))
    }

    @Test
    fun locationMoment_matchesLocationKind_andNotText() {
        val content =
            """<SnsDataItem><TimelineObject><desc>在这里</desc><location latitude="30.5" longitude="104.1" poiName="成都"/></TimelineObject></SnsDataItem>"""
        val moment = MomentProjection.toDto(tid, "wxid_friend", content, null, null)
        assertNotNull(moment.location)
        assertEquals("成都", moment.location?.name)
        assertTrue(MomentProjection.matchesKind(moment, "location"))
        assertFalse(MomentProjection.matchesKind(moment, "text"))
    }

    @Test
    fun nickname_fallsBackToXml_whenContactNameMissingOrSelf() {
        val content =
            """<SnsDataItem><TimelineObject><nickname>XML昵称</nickname><desc>x</desc></TimelineObject></SnsDataItem>"""
        assertEquals("XML昵称", MomentProjection.toDto(tid, "wxid_friend", content, null, null).nickname)
        assertEquals(
            "XML昵称",
            MomentProjection.toDto(tid, "wxid_friend", content, "wxid_friend", null).nickname,
        )
        assertEquals("联系人名", MomentProjection.toDto(tid, "wxid_friend", content, "联系人名", null).nickname)
    }
}
