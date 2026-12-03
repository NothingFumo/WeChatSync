package com.wechatsync.server

import com.wechatsync.server.web.XmlParse
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

/** 朋友圈 XML：评论、回复、点赞、位置解析。 */
class MomentXmlTest {

    private val xml = """
        <SnsDataItem><TimelineObject>
          <comment_user_list>
            <user_comment>
              <comment_id>1</comment_id><comment_64id>0</comment_64id>
              <username>wxid_a</username><nickname>甲</nickname>
              <content>你好</content><create_time>1796000000</create_time>
              <ref_comment_id>0</ref_comment_id>
            </user_comment>
            <user_comment>
              <comment_id>2</comment_id><comment_64id>0</comment_64id>
              <username>wxid_b</username><nickname>乙</nickname>
              <content>回复你</content><create_time>1796000100</create_time>
              <ref_comment_id>1</ref_comment_id>
            </user_comment>
          </comment_user_list>
          <like_user_list>
            <user_comment><comment_id>0</comment_id><username>wxid_c</username><nickname>丙</nickname></user_comment>
            <user_comment><comment_id>0</comment_id><username>wxid_d</username><nickname>丁</nickname></user_comment>
          </like_user_list>
          <location latitude="30.5" longitude="104.1" poiName="成都"/>
        </TimelineObject></SnsDataItem>
    """.trimIndent()

    @Test
    fun parsesLikes() {
        val likes = XmlParse.momentLikes(xml)
        assertEquals(listOf("丙", "丁"), likes.map { it.nickname })
        assertEquals("wxid_c", likes[0].userName)
    }

    @Test
    fun parsesCommentsAndReplyNickname() {
        val comments = XmlParse.momentComments(xml)
        assertEquals(2, comments.size)
        assertEquals("你好", comments[0].content)
        assertNull(comments[0].refCommentId)
        assertEquals("1", comments[1].refCommentId)
        assertEquals("甲", comments[1].refNickname)
        assertEquals(1796000100L, comments[1].createTime)
    }

    @Test
    fun parsesLocation() {
        val location = XmlParse.momentLocation(xml)
        assertEquals("成都", location?.name)
        assertEquals(30.5, location?.latitude)
        assertEquals(104.1, location?.longitude)
    }

    @Test
    fun ignoresLocationWithoutPoiName() {
        val noPoi = """<location latitude="0" longitude="0" poiScale="0"/>"""
        assertNull(XmlParse.momentLocation(noPoi))
    }

    @Test
    fun emptyListsWhenTagsMissing() {
        assertEquals(0, XmlParse.momentLikes("<SnsDataItem/>").size)
        assertEquals(0, XmlParse.momentComments("<SnsDataItem/>").size)
    }
}
