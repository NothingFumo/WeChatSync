# 真实截屏采集（对照素材）

用途：仿原生重渲染的像素级对照 / 校准素材，不是运行时依赖。

- 输出目录 `captures/pc` 与 `captures/phone`（已 `.gitignore`，不入库、不上服务端）。
- 会抢占焦点/点击手机；`batch` 模式会打开会话（将对应会话标为已读）。请按需使用。

## PC（Windows）

```powershell
# 仅截当前微信窗口（已验证：PrintWindow PW_RENDERFULLCONTENT 对 Qt 窗口有效）
powershell -File tools/capture/Capture-PcWeChat.ps1 -Mode current

# 批量：依次点击会话列表行并截图（先 DryRun 看坐标）
powershell -File tools/capture/Capture-PcWeChat.ps1 -Mode batch -DryRun
powershell -File tools/capture/Capture-PcWeChat.ps1 -Mode batch -RowCount 6 -WaitMs 900
```

参数：`-ClickX`（会话列表内点击 x，默认 140）、`-FirstRowY`（首行中心 y，默认 135）、`-RowHeight`（默认 72）。

## 手机（adb）

要求：USB 连接、亮屏解锁、微信在前台。

```powershell
# 仅截当前手机屏幕
powershell -File tools/capture/Capture-PhoneWeChat.ps1 -Mode current

# 批量：点会话行 → 截图 → 返回键 → 下一行（先 DryRun）
powershell -File tools/capture/Capture-PhoneWeChat.ps1 -Mode batch -DryRun
powershell -File tools/capture/Capture-PhoneWeChat.ps1 -Mode batch -RowCount 8
```

参数：`-TapX`（默认 350）、`-FirstRowY`（首行中心 y，默认 450）、`-RowHeight`（默认 158）。
不同分辨率/布局下先 `-DryRun` 核对坐标，再实际执行。
