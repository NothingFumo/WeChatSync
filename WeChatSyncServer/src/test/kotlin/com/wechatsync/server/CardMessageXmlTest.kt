package com.wechatsync.server

import com.wechatsync.server.web.XmlParse
import kotlin.test.Test
import kotlin.test.assertEquals

class CardMessageXmlTest {

    @Test
    fun `transfer type amount and status`() {
        val xml = """
            <msg><appmsg><title><![CDATA[微信转账]]></title><type>2000</type>
            <wcpayinfo><paysubtype>1</paysubtype><feedesc><![CDATA[￥30.00]]></feedesc></wcpayinfo>
            </appmsg></msg>
        """.trimIndent()
        assertEquals(2000, XmlParse.appType(xml))
        val info = XmlParse.transferInfo(xml)
        assertEquals("￥30.00", info.amount)
        assertEquals("待收款", info.status)
        assertEquals("微信转账", XmlParse.text(xml, "title"))
    }

    @Test
    fun `red packet type greeting and label`() {
        val xml = """
            <msg><appmsg><type><![CDATA[2001]]></type>
            <wcpayinfo><receivertitle><![CDATA[恭喜发财，大吉大利]]></receivertitle>
            <sendertitle><![CDATA[恭喜发财，大吉大利]]></sendertitle><scenetext><![CDATA[微信红包]]></scenetext></wcpayinfo>
            </appmsg></msg>
        """.trimIndent()
        assertEquals(2001, XmlParse.appType(xml))
        val info = XmlParse.redPacketInfo(xml)
        assertEquals("恭喜发财，大吉大利", info.greeting)
        assertEquals("微信红包", info.label)
    }

    @Test
    fun `mini program appType skips nested weappinfo type`() {
        val xml = """
            <msg><appmsg><title>我刚领养了一只宠物</title>
            <weappinfo><pagepath>pages/x</pagepath><weappiconurl>https://example.com/icon.png</weappiconurl>
            <type>2</type></weappinfo>
            <sourcedisplayname>燕云十六声官方</sourcedisplayname><appname>燕云十六声官方</appname><type>33</type>
            <appattach><cdnthumbmd5>e833ddced9f961190863932cc178572a</cdnthumbmd5>
            <cdnthumbwidth>720</cdnthumbwidth><cdnthumbheight>576</cdnthumbheight></appattach>
            </appmsg></msg>
        """.trimIndent()
        assertEquals(33, XmlParse.appType(xml))
        val info = XmlParse.miniProgramInfo(xml)
        assertEquals("我刚领养了一只宠物", info.title)
        assertEquals("燕云十六声官方", info.appName)
        assertEquals("https://example.com/icon.png", info.iconUrl)
        assertEquals("e833ddced9f961190863932cc178572a", info.thumbMd5)
        assertEquals(null, info.thumbUrl)
    }

    @Test
    fun `file card parses size extension and source`() {
        val xml = """
            <msg><appmsg><title>Codex 数据标注事件：1000 万赔偿.pdf</title><type>6</type>
            <appattach><totallen>751318</totallen><fileext>pdf</fileext></appattach>
            </appmsg><appinfo><version>7</version><appname>微信电脑版</appname></appinfo></msg>
        """.trimIndent()
        assertEquals(6, XmlParse.appType(xml))
        val info = XmlParse.fileInfo(xml)
        assertEquals("Codex 数据标注事件：1000 万赔偿.pdf", info.title)
        assertEquals(751318L, info.size)
        assertEquals("pdf", info.ext)
        assertEquals("微信电脑版", info.source)
    }

    @Test
    fun `link video card parses thumbnail source and subtype`() {
        val xml = """
            <msg><appmsg><title>视频标题</title><des>UP主：某某</des><type>4</type>
            <url>https://b23.tv/x</url><appattach><cdnthumbmd5>b3fe73acb2474b9fb61555bb9490b76f</cdnthumbmd5>
            <cdnthumbwidth>500</cdnthumbwidth><cdnthumbheight>400</cdnthumbheight></appattach></appmsg>
            <appinfo><appname>哔哩哔哩</appname></appinfo></msg>
        """.trimIndent()
        val info = XmlParse.linkInfo(xml)
        assertEquals(4, info.appType)
        assertEquals("视频标题", info.title)
        assertEquals("UP主：某某", info.desc)
        assertEquals("https://b23.tv/x", info.url)
        assertEquals("b3fe73acb2474b9fb61555bb9490b76f", info.thumbMd5)
        assertEquals("哔哩哔哩", info.source)
    }

    @Test
    fun `system template replaces nickname placeholders`() {
        val xml = """
            <sysmsg type="sysmsgtemplate"><sysmsgtemplate><content_template type="tmpl_type_profile">
            <plain><![CDATA[]]></plain>
            <template><![CDATA["${'$'}username${'$'}"邀请"${'$'}names${'$'}"加入了群聊]]></template>
            <link_list>
            <link name="username" type="link_profile"><memberlist><member>
            <username>wxid_a</username><nickname>张三</nickname></member></memberlist></link>
            <link name="names" type="link_profile"><memberlist><member>
            <username>wxid_b</username><nickname>李四</nickname></member></memberlist></link>
            </link_list></content_template></sysmsgtemplate></sysmsg>
        """.trimIndent()
        assertEquals("\"张三\"邀请\"李四\"加入了群聊", XmlParse.systemText(xml))
        assertEquals("", XmlParse.systemText("<sysmsg type=\"mmchatroomtopmsg\"><mmchatroomtopmsg /></sysmsg>"))
        assertEquals("对方已取消", XmlParse.systemText("<voipmsg><VoIPBubbleMsg><msg><![CDATA[对方已取消]]></msg></VoIPBubbleMsg></voipmsg>"))
    }

    @Test
    fun `channels feed fields`() {
        val xml = """
            <msg><appmsg><title>当前微信版本不支持展示该内容</title>
            <finderFeed><mediaList><media><coverUrl><![CDATA[https://example.com/cover.jpg]]></coverUrl>
            <videoPlayDuration>56</videoPlayDuration></media></mediaList><nickname>燕云十六声</nickname>
            <desc>国内首批</desc></finderFeed><type>51</type></appmsg></msg>
        """.trimIndent()
        assertEquals(51, XmlParse.appType(xml))
        val info = XmlParse.channelsInfo(xml)
        assertEquals("燕云十六声", info.nickname)
        assertEquals("国内首批", info.desc)
        assertEquals("https://example.com/cover.jpg", info.coverUrl)
        assertEquals(56, info.duration)
    }

    @Test
    fun `chat record decodes entities and counts data items`() {
        val xml = """
            <msg><appmsg><title>群聊的聊天记录</title>
            <des>小西:&#x20;[图片]&#x0A;小西:&#x20;[图片]</des><type>19</type>
            <recorditem><![CDATA[<recordinfo><info>x</info><datalist count="2"><dataitem /><dataitem /></datalist></recordinfo>]]></recorditem>
            </appmsg></msg>
        """.trimIndent()
        assertEquals(19, XmlParse.appType(xml))
        val info = XmlParse.chatRecordInfo(xml)
        assertEquals("群聊的聊天记录", info.title)
        assertEquals("小西: [图片]\n小西: [图片]", info.desc)
        assertEquals(2, info.count)
    }
}
