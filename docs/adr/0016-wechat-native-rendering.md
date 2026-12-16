# 微信仿原生渲染、长图导出与真实截屏对照

## 背景

展示端需要"像微信原生"：聊天界面按微信 4.x 的视觉呈现，并支持导出"微信原生截图风"的长图。
同时希望保留双端（PC 微信 / 手机微信）真实界面截屏，用于校准与对照。

可选路径：数据驱动仿原生重渲染、真实窗口/手机截屏、二者混合。

## 决策

- **主线：数据驱动仿原生重渲染**。复用已同步的数据库、头像（head_image.db）、媒体（图片/视频/朋友圈）与微信表情资源；
  前端组件按微信样式渲染。
- **双端自适应**：同一套 React 组件树按 `768px` 断点响应式切换——窄屏为手机竖屏样式（`#ededed` 底、17px 居中顶栏），
  宽屏为 PC 分栏样式（现有 Rail + 会话列表 + ChatView，`#FAFAFA` 底、15px 顶栏）。
  PC 端消息气泡、卡片按 PC 微信实测（`captures/pc/` 本地对照）区分于手机端：卡片底色 `#EEEEF0`、
  正文 `#191919`、辅助文字 `#9F9FA6`；手机端沿用 Android 原生 9-patch 与布局参数。
- **导出长图范围**：`chat_only`——仅会话顶栏 + 消息区，不含手机状态栏、底部输入框；
  前端用 `html-to-image` 对 390px 宽的离屏容器按 2x 像素比导出 PNG。
- **表情素材**：复制 105 张 `wxemoji` 图片到 `web/public/wxemoji`，
  正文中命中别名（`[微笑]` 等，最长优先）替换为图片，其余文本仍按搜索词高亮。
- **五种专属卡片**：转账（`transfer`）、红包（`redpacket`）、小程序（`miniprogram`，含 33/36）、
  视频号（`channels`，含 51）、聊天记录（`chatrecord`，含 19）。服务端从真实微信消息 XML 解析专属字段
  （`wcpayinfo`/`finderFeed`/`weappinfo`/`recorditem`，`XmlParse` 新增 CDATA 与实体解码、剔除嵌套 `<weappinfo><type>`），
  渲染参数以 Android 微信原生资源与布局为准：
  - 转账：`layout/vf`（From）、`layout/x0`（To），`ChattingItemAppMsgRemittanceFrom`（`pe`）/`RemittanceTo`（`re`）；
  - 红包：`layout/uo`（From）、`layout/w_`（To），`ChattingItemAppMsgC2C`（`f4`/`i4`）；
  - 小程序：`layout/dza`、`ChattingAppBrandMvvmView`（`inflate 2131493600`）；
  - 视频号：`layout/dzi`、`ChattingFinderFeedMvvmView`（`inflate 2131493619`）；
  - 聊天记录：`layout/e01`/`e0f` + 内容 `layout/e0r` + 来源行 `layout/e0w`，`ChattingRecordMvvmView` / `ChattingItemAppMsgRecordMvvm`。
  通用气泡 9-patch 实测：`bxx/by6`（橙 `#FA9D3B`、按下 `#E18D35`）、`c06/c0h`（白 `#FFFFFF`、按下 `#E5E5E5`），
  圆角约 4dp、尾部突出 5dp、尾部纵向中心约 20dp。
  - 转账/红包宽 `236dp`；转账图标 34dp、金额 16dp、状态 13dp、底部栏高 20dp、底栏文字 10dp；红包图标 40dp、标题 17dp 粗体、副标题 12dp、底栏高 23dp、底栏文字 10dp 70% 白；
  - 小程序：左右 10dp、顶 12dp，图标 20dp、来源 12dp `#8C000000`、标题 17dp `#E5000000`、封面 240×192dp `#EEEEF0`、分割线 0.5dp `#1A000000`、footer 20dp 高 + 12dp 图标 + 12dp 文案；
    PC 端实测：卡体 245dp + 5dp 尾，底色 `#EEEEF0`，头部左/上内边距 12dp/10dp，图标 20dp、来源 13dp `#9F9FA6`、标题 16dp `#191919`；
    封面位于 `appattach`：解析 `cdnthumbmd5` 为 `appThumbMd5`（本地 `msg/attach` 缓存 `_t.dat` 经现有 `/image` 接口解密），
    `thumburl` 为 http(s) 时解析为 `appThumbUrl`；封面区左右 6dp、高 192dp、圆角 4dp、`object-cover`；底部 29dp 来源行（12dp 图标 + 12dp 文案 `#9F9FA6`）。
    封面缩略图尚未同步或解密失败时回退 `#EEEEF0` 占位与水印，不阻塞卡片显示；
  - 文件（appmsg type 6）：解析 `fileExt`（`appattach/fileext`，回退文件名后缀）、`fileSize`（`appattach/totallen`）、
    `fileSource`（外层 `appinfo/appname`，如“微信电脑版”）；PC 端卡体 245dp + 5dp 尾、底色 `#EEEEF0`、内边距 12dp，
    标题 16dp `#191919` 最多 2 行，大小 12dp `#9F9FA6`（按 1024 进制显示 `K/M/G`），右侧 30×40dp 文件图标
    （Word `#137EE2` W、PDF `#E54949` PDF，另覆盖 X/P/压缩包/通用扩展名），有 `fileSource` 时底部显示 14dp 微信图标 + 来源文案；
  - 链接/视频链接（appmsg type 4/5）：`linkTitle`、`linkDesc`、`linkUrl`、`appThumbMd5/appThumbUrl`（`appattach/cdnthumbmd5` 或 http `thumburl`）、
    `linkSource`（`sourcedisplayname` 或 `appinfo/appname`）、`appType`；PC/手机端卡片复用小程序的灰底卡体，左侧标题 16dp 最多 2 行、摘要 12dp 最多 2 行，
    右侧 48×48dp 圆角缩略图（缓存命中显示图片，否则灰底链接图标；`appType=4` 叠加播放按钮）；`appType=1` 按普通文本气泡显示；
  - 接龙（appmsg type 53）：`kind=solitaire`，正文取 `title`，按普通气泡保留换行展示；
  - 拍一拍（appmsg type 62）：`kind=pat`，`systemText` 取 `title`，按居中 12dp `#b2b2b2` 系统提示渲染，不带头像与气泡；
  - 视频号直播/商品分享（appmsg type 50）：`kind=channelslive`，解析 `findernamecard` 昵称与头像，灰底卡片展示标题与作者行；
  - 自定义表情图（appmsg type 8）：`kind=sticker`，解析 `appattach/cdnthumbmd5` 经 `/image` 缓存解密显示（150×150dp 上限），
    未命中缓存时回退 `[表情]` 文本气泡；
  - 通话气泡（local_type 50）：`kind=voip`，从 `<voipmsg><VoIPBubbleMsg><msg>` 取 `systemText`，按居中系统提示渲染；
  - 系统消息（local_type 10000/10002 及 appmsg 系统提示）：新增 `systemText` 字段，服务端统一解析 `replacemsg`、
    `sysmsgtemplate`（用 `link_list/member/nickname` 替换 `$placeholder$`）、`revokemsg` 文案与 `voipmsg`；
    `mmchatroomtopmsg` 等内部状态返回空串，前端不渲染原始 XML；前端 `MessageDto` 同时保留 `appType`、`linkSource`。
  - 视频号：手机端宽 `280dp`、圆角 4dp、封面高 192dp、播放按钮 40dp、底部渐变 `#00000000→#33000000`、说明 14dp 90% 白、作者行 12dp 白、视频号图标 16dp 着色 `#FA9D3B`；
    PC 端实测卡体 245dp、高 192dp、无封面时背景透明露出聊天底 `#FAFAFA`、仅底部 64dp 渐变 `rgba(0,0,0,0.55)→透明`、作者行图标与文字为白色；
  - 聊天记录：标题 17dp `#E5000000`（最多 2 行）、预览 14dp `#8C000000`（最多 3 行）、来源行 10dp `#8C000000` + 8dp `#E4E4E4` 圆点。
  红包图标为 `redpacket-icon.webp`，转账图标为 `transfer-icon.png`。
  服务端解析 `redPacketLabel`（`wcpayinfo/scenetext`）供红包 footer 使用。
- **真实截屏采集**：`tools/capture/Capture-PcWeChat.ps1`（Win32 `PrintWindow(..., PW_RENDERFULLCONTENT=2)`）与
  `Capture-PhoneWeChat.ps1`（`adb screencap` + `input tap`/返回键），输出到本地 `captures/`（`.gitignore`，不入库、不上服务端）。
  `batch` 模式会抢焦点、点击会话（导致已读），坐标参数需按窗口/设备布局校准，先 `-DryRun` 核对。

## 验证

- PC：`PrintWindow(..., 2)` 对 Qt 微信窗口（类 `Qt51514QWindowIcon`，1118×587）有效，采样 2275/2310 像素非黑。
- 手机：`adb exec-out screencap -p` 成功（`com.tencent.mm`，1116×2480，微信在前台）。
- 前端：`pnpm build`（含 `tsc --noEmit && vite build`）通过；`pnpm test` 通过。
- 原生布局核对：确认资源 ID、布局层次、尺寸与配色。
- 历史对照：PC 微信 4.2 的五类卡片真实渲染截图保留在本地 `captures/pc/native-cards-pc-*.png`（`.gitignore`），用于视觉回归对照，
  

## 后果

- 前端新增依赖 `html-to-image`；新增 `src/components/RichText.tsx`、`src/lib/wechat-emoji*.ts`、`public/wxemoji/`。
- 当前已覆盖实测数据中出现的全部消息类型：文本（含表情）、图片、视频、语音、位置、名片、引用、链接/视频链接、
  文件、转账、红包、小程序、视频号、视频号直播/商品分享、聊天记录、接龙、拍一拍、自定义表情图、通话提示、
  系统消息与撤回三种视图；未知 local_type 仍回退 `[暂不支持的消息类型]`。
- 小程序/链接/自定义表情的缩略图依赖本机微信已下载并同步到 `mirror/msg/attach` 的缓存文件；
  未命中缓存时回退占位或 `[表情]`；文件卡片只展示文件名、大小、类型图标与来源，打开/下载仍由原微信客户端负责。
- 截屏采集脚本依赖固定坐标，微信窗口尺寸或手机会话列表变化后需重新校准参数。
- 
- `redPacketLabel` 由 `MessageDto` 承载并写入生成契约，红包底部文案可按 `wcpayinfo/scenetext` 原生显示。
- `appThumbMd5`、`appThumbUrl`、`appType`、`linkSource`、`systemText`、`fileSize`、`fileExt`、`fileSource` 由 `MessageDto` 承载并写入生成契约。
