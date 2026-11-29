# 数据库仅行级通道,加密库文件不进文件镜像

> 存储形态已被主仓 ADR-0008 取代:重建库改为 SQLCipher 加密库(无明文副本);"仅行级通道"决策不变。

用户决策(grilling Q11-A):数据库同步**不走文件传输**。服务器只接收客户端解密的行级变更,
重建明文 SQLite(`data/accounts/<wxid>/db/...`);`db_storage/` 加密库文件(.db/-wal/-shm)
不属于文件镜像范围。密钥(dbKey 等)仍版本化同步(明文,备份与媒体解密用途)。

- **Status**: superseded by 主仓 ADR-0008(仅存储形态部分)
- **Considered Options**: 双通道(文件镜像 + 行级,早期 CONTEXT 草案):冗余存储且违背用户明确指令;仅行级(采纳)。
- **Consequences**: 服务器无微信原始加密库,无法离线重解;完整性依赖客户端行级推送;
  `db_storage/` 目录在镜像中不存在,`resolveMirrorTarget` 对客户端上传的 db 路径照常落盘(防御性,不拒绝)。
