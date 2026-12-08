# 密钥链：C# 内存读取，密钥版本化同步到服务器

密钥获取以 C# 实现纯内存读取链（进程枚举 → 模块镜像读取 → `global_config` 扫描 → 指针链 → `movabs` XOR 密钥提取 → dbKey/imageXorKey/imageAesKey），替代早期方案；本地 DPAPI 缓存 + 运行时重取循环。密钥文件**版本化上传服务器**（`keys/<wxid>/<时间戳>.txt`，追加不覆盖），满足"密钥也同步到服务器"。

- **Status**: accepted
- **Considered Options**:
  - 子进程调用独立密钥工具并解析 stdout：依赖构建产物、控制台闪烁、stdin 阻塞语义需要处理。
  - 仅 DPAPI 本地存储：密钥不上传，违背指令。
  - C# 实现（采纳）：无子进程依赖，版本自适应逻辑已验证；密钥链同时是密钥门控的数据源。
- **Consequences**: 依赖 Weixin.exe 登录运行（无管理员权限）；实现需逐版本锚点维护（`global_config` 偏移漂移由指针链自适性消化）。
