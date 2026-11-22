# Windows Agent 安装说明（0.9）

> GitHub 脱敏参考副本（2026-11-22）：部署标识已替换为示例，内部实测附件不公开。此副本不是新的正式手册交付，原版本与验收边界保持不变。

新版安装包支持“接入码 → 主动登记 → 管理员审批 → 自动采集”。完整安装步骤、网络前提、域账户权限和排障方式见同包 **ONBOARDING.md**，或仓库 [接入与日志指南](agent-onboarding-and-logs.md)。

从 Portal「接入配置 → 接入新代理」下载 `agent.json`、`enrollment.code` 和安装包，在目标主机以管理员身份运行：

```powershell
.\Install-WindowsAgent.ps1 -ConfigFile .\agent.json -EnrollmentCodeFile .\enrollment.code
```

域服务账户在 Windows 凭据窗口输入；支持 `-GmsaAccount 'DOMAIN\monitor$'`。脚本生成随机代理标识并显示，请与 Portal 待审批列表核对。批准后自动采集，无需重启。

已有独立令牌的手工预注册方式继续支持：

```powershell
.\Install-WindowsAgent.ps1 -ConfigFile .\agent.json -TokenFile .\collector.token
```

安装脚本为首次安装使用，不覆盖已有服务、程序目录或数据目录。安装到 `C:\Program Files\DBMonitor\Agent`，配置和令牌在 `C:\ProgramData\DBMonitor\Agent`，日志在其 `data\logs` 下。目录仅允许 SYSTEM、管理员和指定服务账户访问，服务账户对程序与配置只读、对 data 可写。密码由 Windows SCM 管理。

可通过经过认证和加密的 WinRM/PSRP、RDP 文件复制或既有运维分发工具上传发行包。不要上传 SERVER.txt、SSH 私钥或整个本地工作目录。每台主机分别安装，不克隆已安装的 ProgramData 身份文件。

必须先放行实际出口 IP 到接收端 HTTPS 10081；Portal 管理使用 HTTPS 8443。证书应使用受信任链或配置中的准确 SHA-256 指纹，程序同时检查名称和有效期。SQL Server 使用 Windows 集成认证，权限脚本见 `Grant-MonitoringAccess.sql`。Agent 服务正常运行并不代表 SQL 连接或 DMV 权限正常，请在 Portal「采集状态」核对。

当前包为内部试点包，未做 Authenticode 商业签名。请核对下载包 SHA-256；发行流程会输出散列值。Oracle / MySQL 适配器待实现。
