# 媒体密钥增加离线派生通道（dbKey 仍只走内存读取）

`imageXorKey` / `imageAesKey` 此前只从 `Weixin.exe` 进程内存的 `cfg` 槽位提取（`0x2B8` / `0x2F8` 两候选）。这对微信改版很脆弱：槽位一漂移，提取到的就不是密钥而是垃圾值，而图片解密失败的现象与"密钥没提取到"完全一样。

- **Status**: accepted
- **Considered Options**:
  - 只依赖内存提取（现状）：槽位随版本漂移，且要求微信进程处于登录运行状态。
  - **离线派生 + 真实密文自验证（采纳）**：从 MMKV 统计文件名取 code，纯算术推出媒体密钥，再用账号目录里的 `.dat` 解密首块验证。
  - 把 dbKey 也做成离线派生：**不可行**，dbKey 不在磁盘明文里。
- **Consequences**:

## 派生算法（实测逐位吻合）

```text
code       = 文件名 key_<code>_*.statistic 的第一个数字段
cleanWxid  = wxid_example_203d → wxid_example（剥 4 位机器后缀）
imageAesKey = MD5(code + cleanWxid) 的 32 位小写 hex
imageXorKey = code & 0xFF
```

来源：`%APPDATA%\Tencent\xwechat\{net,ilink,...}\kvcomm\key_<code>_*.statistic`。

验收：本机 `code=311080687` 派生出的 aesKey 与密钥文件里的 `imageAesKey` 完全一致，`code & 0xFF = 0xEF` 与 `imageXorKey` 一致；再用 `msg/attach` 下的 V2 `.dat` 解密首 16 字节，命中 JPEG 魔数。

## 与内存提取的关系

- **不是替代**：dbKey（SQLCipher 库口令）仍然只能从进程内存取，缺它数据库同步整体被门控。
- **是校验 + 兜底**：`KeyStore` 在「提取成功后」与「加载 DPAPI 缓存后」两处调用派生。
  - 派生值通过真实 `.dat` 验证 → 直接采用（覆盖内存值）。
  - 派生值未验证（找不到样本）→ 只在内存值缺失时兜底，避免多账号下张冠李戴。
- 归属判定：多账号时文件名里的 code 不标明属于哪个账号，因此以「能否解开本账号目录下的密文」作为判据，而不是假设文件顺序。

## 边界

- 微信未运行且本地没有 dbKey 缓存时，派生只能给出媒体密钥，无法建库同步——`KeySyncService` 也要求 dbKey 非空才上传密钥版本，所以这种情况不产生半残的密钥文件。
- 派生只在启动/提取时算一次（扫描 `kvcomm` 文件名 + 抽样至多 300 个 `.dat` 的文件头），不进热路径。

## 未做

- `wxgf`（`\x07\x08V1\x08\x07`，HEVC 封装）仍不支持：需要调微信自带 `VoipEngine.dll` 或引入 ffmpeg，接口返回明确的格式错误（`不支持的图片格式(wxgf 等)`）。
