# DB Monitor 安装部署与升级手册

> GitHub 脱敏参考副本（2026-11-22）：部署标识已替换为示例，内部实测附件不公开。此副本不是新的正式手册交付，原版本与验收边界保持不变。

发行版本 v1.2.3　编制日期 2026年11月11日

四川长虹佳华信息产品有限责任公司

本手册供系统管理员、DBA 和实施工程师使用，覆盖离线准备、首次安装、SQL Server 与 Always On 接入、旧版本升级、验收、备份、回退和卸载。新环境先完成第 2 至 7 章；已有环境先按第 8 章判断哪些组件需要升级。不要用卸载后重装代替升级。

DB Monitor 产品所有权归四川长虹佳华信息产品有限责任公司所有。第三方组件适用发行包内各自的许可证。本手册不提供 SQL Server、Windows 或其他第三方产品的使用许可。

## 1 交付内容与实际版本

本次是完整安装介质与统一手册交付，整合此前已发布的备份监控、多邮件服务商配置及紧凑布局，没有新增运行功能或修改采集算法。新装可直接使用本包，无需再安装旧基础包和逐个补丁。程序直接复用已冻结交付物，并核对每个程序文件的 SHA-256。发行编号和实际组件版本分别管理。

| 项目 | 本次版本或文件 | 用途 |
|---|---|---|
| 完整发行包 | v1.2.3 | 标识本次安装脚本和文档的整体交付 |
| Portal | 1.2.2 | 管理界面、备份监控、多邮件服务商与告警诊断 |
| Receiver | 1.1.5 | Agent 登记、认证和数据接收 |
| Windows Agent | 1.2.0 | Windows 域认证、分层性能、SQL日志和备份采集 |
| 服务端压缩包 | DBMonitor-Server-v1.2.3-linux-x64.tar.gz | 两个服务、自带运行时、安装和备份卸载脚本，内含 Agent 下载包 |
| Agent 压缩包 | DBMonitor-Agent-v1.2.3-win-x64.zip | 程序、安装升级卸载脚本、权限模板 |
| 文档压缩包 | DBMonitor-v1.2.3-Documents.zip | 本手册 Word/PDF/Markdown、接入速查、使用要点、验证和版本记录 |

`RELEASE.json` 记录实际版本，`SHA256SUMS.txt` 校验交付文件，包内 `SHA256SUMS.json` 校验展开后的文件。`BINARY-PROVENANCE.json` 记录程序来自哪个历史归档及每个程序文件的哈希。授权签发工具和签发私钥不放入客户安装包。

已经运行 Portal 1.2.2、Receiver 1.1.5、Agent 1.2.0 时，程序已是本次最新组合。安装包叫 v1.2.3，而健康接口显示上述组件版本是正常现象。本次交付不代表已升级客户现场。本手册与同包《使用手册》已合并此前补充说明，无需另外拼接旧版手册。

## 2 架构与支持范围

一台 Ubuntu 同时运行 Portal 和 Receiver，使用本机持久磁盘上的 SQLite 保存配置、监控历史和告警。Windows Agent 使用 Windows 服务身份查询 SQL Server，通过 HTTPS 主动上报。浏览器连接 Portal；Ubuntu 无需直接登录业务 SQL Server。

当前是单机监控服务端，不依赖 Docker、外部 SQL Server、MySQL 或 PostgreSQL 元数据库。双 Agent 可提高采集可用性，但不能替代监控服务器的备份恢复。不要让多套服务同时写同一组 SQLite 文件，也不要将 SQLite 放在 SMB、NFS 或临时磁盘上。

| 对象 | 范围 | 验证情况 |
|---|---|---|
| 服务端操作系统 | Ubuntu Server 24.04 LTS x86_64 | 已在 24.04.5 验证，安装脚本限定此系列 |
| Agent 操作系统 | Windows Server 2019、2022、2025 x64 | 2025 已验证，2019/2022 为兼容目标，需现场验收 |
| SQL Server | SQL Server 2022 16.x，Windows 域认证 | 已有 16.0.1000.6 和 16.0.4295.3 场景记录；备份四组查询实测2022 RTM，其他CU逐项验收 |
| SQL Server 兼容目标 | SQL Server 2019 15.x | 性能查询按此版本兼容设计，尚未完成全部实机与日志场景验收 |
| Always On | Windows SQL Server 普通可用性组 | 物理实例和 Listener 分别配置，采集 AG 角色及同步状态 |
| 浏览器 | 受支持的 Edge、Chrome 桌面版 | Edge 已验证，建议至少 1440×900 |
| 暂不交付的适配器 | Oracle、MySQL、MariaDB | 仅预留扩展设计，尚无实际采集能力 |

SQL Server Express 无 SQL Agent，不能监控其作业调度。巡检报告、AD/SSO仍未交付。

SQL Server 2017 及更早版本、SQL Server 2025、SQL Server on Linux、Azure SQL Database/Managed Instance、FCI、分布式 AG 和完整 WSFC 仲裁管理不列入已验证范围。不能以 TCP 能连接推断所有查询和日志都受支持。

程序为 .NET 10 自包含发行，无需安装 .NET SDK，也无需在安装时访问 NuGet。SQLite、Microsoft.Data.Sqlite 和 Microsoft.Data.SqlClient 随包提供；精确依赖版本以 `DEPENDENCIES.json` 为准。域认证、SQL 功能及许可条件仍受客户 AD 和微软产品约束。

## 3 硬件与容量准备

以下为规划起点，不是吞吐容量承诺。当前性能采集为 15 秒，状态默认 60 秒，元信息 300 秒；数据库日志独立采集，每轮结束等待 30 秒，实际延迟还包括查询、排队和上传耗时。

| 场景 | CPU | 内存 | 本地持久 SSD 可用空间 |
|---|---|---|---|
| 验证环境 1至2个实例 | 2 vCPU | 8 GiB 建议 | 至少 50 GiB |
| 小规模部署约1至10个实例 | 4 vCPU 起 | 8至16 GiB 起 | 100至200 GiB 起 |
| 更多实例或较多数据库文件 | 按实际采集并发测算 | 按查询和采集峰值测算 | 根据3至7天实测增长量规划 |
| 每台 Windows Agent 增量资源 | 预留约1 vCPU | 预留约1 GiB | 至少2 GiB，另计长期升级备份 |

SQL 主机还必须满足业务数据库自身的资源需求。两节点 AG 建议每个节点各装一个 Agent，并确认两台 Agent 都能访问所绑定的节点实例；每个对象可设置首选 Agent 和备用来源。平台配置上限不等于已验证性能容量。

容量估算要包含原始批次、选定采样、索引、SQLite WAL、数据库日志、告警证据及备份。例如每次每实例 100 KiB、15 秒采集、7 天、两路采集，仅原始样本约 7.7 GiB/实例；再计选定样本等开销，不能只按这一数字准备磁盘。日志大小和数据库文件数量会改变实际容量。

原始性能样本保留 7 天，数据库日志事件保留 30 天，历史告警默认查询最近一个自然月、保留 90 天；未恢复告警保留有限核心证据。组件诊断日志有独立数量和保留限制，通常最多 14 天/50,000 条。备份须放到独立受保护位置，不把临时快照当长期备份。

其中50,000条是服务端集中诊断记录上限；组件本地文件按约5 MiB轮转，最多10个文件及14天。实际可追溯时间取决于先达到的限制。

Agent 的性能与日志缓存分别受 `maxSpoolMiB` 限制，默认各 64 MiB，合计需预留约 128 MiB，另计程序日志和升级备份。超过容量或 24 小时上传缓存过期会记录缺口，不能保证任意长时间离线均不丢历史。

资源说明：Portal 1.1.8 已修复此前大量历史样本驻留导致的24小时趋势查询内存问题，本包已包含该修复。试点曾使用的384 MiB是管理员设置的systemd服务上限，不是产品固定上限，安装器不设置该值。客户应按实际数据量、并发和保留天数验收1/4/24小时趋势，不照抄试点限额。

备份作业运行历史保留90天且全平台最多100,000条；最近完成备份列表来自msdb近30天最多100条。达到条数上限、接入前历史已被清理或采集中断时，实际可追溯时间可能缩短。扩展数据盘应使用持久本地块设备，保留挂载依赖并验证开机挂载，不在未确认内容的磁盘上格式化。

## 4 网络与离线依赖

### 4.1 网络连接

| 发起方 | 目标 | 端口或协议 | 作用 |
|---|---|---|---|
| 管理员浏览器 | Portal | HTTPS TCP 8443 | 登录、配置、告警和图表 |
| Windows Agent | Receiver | HTTPS TCP 10081 | 登记、审批轮询、心跳、采样和日志上传 |
| Portal 服务 | Receiver 地址 | HTTPS TCP 10081 | 服务状态和接入相关检查；服务器自身也要能解析访问该地址 |
| Windows Agent | 各 SQL 物理实例、Listener | TCP 实际实例端口 | 通常1433，自定义端口按现场配置 |
| Windows 节点 | 域 DNS、域控制器 | 客户 AD 所需网络 | 名称解析、Kerberos/域认证、策略 |
| Ubuntu | 内部 DNS和时间源 | DNS、NTP按客户配置 | 名称解析和时间一致 |
| Ubuntu | 邮件或短信服务 可选 | SMTP按25/465/587等实际端口；M365身份服务和Graph或短信网关通常443 | 内网Exchange可离线使用；M365需要互联网出站 |
| 运维终端 | Ubuntu或Windows | SSH、RDP、WinRM按运维策略 | 安装维护使用，非Agent运行必需 |

Agent 主动出站，不需要开放供 Ubuntu 反向调用的 Agent 入站端口。内网部署无需向公网发布 SQL Server。云安全组、NAT、宿主防火墙、客户出口策略和 Ubuntu 监听必须逐层检查；RDP 或 WinRM 可达不代表 10081 可达。

建议用固定内网 DNS 名称，例如 `monitor.example`。以下域名、域账号和地址均为占位示例，执行前替换。若客户端和 Ubuntu 使用不同 DNS 路径，确保均指向可访问地址，避免公网 NAT 回环不支持导致 Ubuntu 无法访问自己的 Receiver。

### 4.2 完全离线准备

Ubuntu 24.04 需 systemd、Python 3.12、OpenSSL、CA 证书和 .NET 原生库。可在联网准备阶段按客户策略安装：

```bash
sudo apt-get update
sudo apt-get install -y python3 openssl ca-certificates tzdata \
  libc6 libgcc-s1 libstdc++6 zlib1g libicu74 \
  libssl3t64 libgssapi-krb5-2
```

完全离线现场应提前准备匹配 Ubuntu 24.04 x86_64 的内部软件源或完整依赖包。DB Monitor 安装脚本不下载操作系统依赖。SQL Server、AD、浏览器和操作系统应使用客户支持的补丁基线。Windows 需要 64 位 Windows PowerShell 5.1；缺少 Visual C++ 2015至2022 x64 运行库时，按微软官方介质预装。

浏览器与 Agent 使用同一证书身份；SAN 必须覆盖实际 DNS 名或 IP，证书未过期，系统时间正确。客户 CA 证书优先，服务端私钥使用无口令 PEM 并由文件权限保护。自签名仅用于受控部署，核对 SHA-256 指纹后分发公钥证书，不能分发私钥。不要通过关闭 TLS 校验解决问题。

## 5 首次安装 Ubuntu 服务端

### 5.1 校验和解压

把压缩包放到受控安装目录。从可信交付渠道取得校验值。只传 Server 包时单独计算并人工核对；完整交付文件均在同目录时才可用 `sha256sum -c SHA256SUMS.txt`。

```bash
sha256sum DBMonitor-Server-v1.2.3-linux-x64.tar.gz
tar -xzf DBMonitor-Server-v1.2.3-linux-x64.tar.gz
cd DBMonitor-Server-v1.2.3-linux-x64
```

安装前检查 `timedatectl`、`df -h`、DNS及8443/10081端口是否可用。应用、配置、数据目录必须为新的独立目录，脚本拒绝覆盖已有安装。已存在目录时先判断是升级、卸载保留数据还是上次安装中断，不直接删除。

### 5.2 使用客户证书安装

以下为标准路径安装；执行时交互输入初始管理员密码，不在命令行放明文密码。

```bash
sudo bash ./install.sh --server-host monitor.example \
  --tls-cert /secure/monitor.crt \
  --tls-key /secure/monitor.key --admin-user admin
```

仅在没有客户证书的受控试用场景，改为：

```bash
sudo bash ./install.sh --server-host monitor.example \
  --self-signed --admin-user admin
```

两种证书模式二选一。密码为12至128字符；无人值守可用 `--admin-password-file` 指向权限0600或0400的本地文件，使用后按客户凭据策略处理。默认监听 `0.0.0.0` 的 HTTPS 8443和10081；可用 `--portal-port`、`--receiver-port` 明确指定，两个端口必须不同。

脚本创建专用系统服务身份，初始化一次配置与许可证安装身份，建立一个自然月试用期，再启动服务。若最后健康检查失败，保留已生成配置，查看日志继续排查，不能重跑初始化或删除许可证文件来重置试用期。

### 5.3 标准安装目录

| 内容 | 默认位置 |
|---|---|
| Portal程序 | /opt/dbmonitor/portal |
| Receiver程序 | /opt/dbmonitor/receiver |
| Portal配置和TLS | /etc/dbmonitor/portal |
| Receiver配置和TLS | /etc/dbmonitor/receiver |
| 安装来源记录 | /etc/dbmonitor/installation.json |
| 用户、告警、Portal日志和Agent下载包 | /var/lib/dbmonitor/portal |
| 采样SQLite及Receiver日志 | /var/lib/dbmonitor/receiver |
| 托管配置、数据库事件、许可证身份 | /var/lib/dbmonitor/control |
| systemd服务 | dbmonitor-portal.service、dbmonitor-receiver.service |

可用 `--app-dir`、`--config-dir`、`--data-dir`、`--service-prefix` 指定独立新路径和服务前缀，后续维护必须使用对应安装记录。门户本地账号与 Agent 的 Windows 域账号分开管理。

### 5.4 服务端验收

```bash
sudo systemctl is-active dbmonitor-portal dbmonitor-receiver
curl --cacert /secure/monitor-ca.crt \
  https://monitor.example:8443/healthz
curl --cacert /secure/monitor-ca.crt \
  https://monitor.example:10081/healthz
```

客户 CA 场景使用实际 CA 链；自签名可使用安装生成的公钥证书副本。应返回 `status: ok`，Portal为1.2.2，Receiver为1.1.5。打开 `https://monitor.example:8443/` 登录，配置防火墙和安全组允许所需来源。安装器不自动修改防火墙。

## 6 安装 Agent 和 SQL 权限

### 6.1 域身份与权限

为采集准备独立域服务账号或域组，例如 `CONTOSO\DbMonitorReaders`。建议在每个 AG 节点安装 Agent；也可使用能访问全部目标的域内独立采集机。Agent 的 SQL 连接始终使用 Windows 服务身份，Ubuntu 不保存该域账号密码。普通域服务密码保存在 Windows 服务控制管理器；gMSA 需先按 AD 策略部署并单独验收。

DBA 在每个物理 SQL 实例上分别审核并执行包内 `Grant-MonitoringAccess.sql`：替换 `@Principal`，按需把 `@EnableErrorLog` 和 `@EnableBackupMonitoring` 从0改为1。两个开关独立，需读取SQL日志和备份时都显式启用。只在一个 AG 主节点授予登录权限，不会自动覆盖另一个实例。

- 核心权限包括查看实例性能状态、数据库及定义元数据。SQL Server 2022使用 `VIEW SERVER PERFORMANCE STATE`，2019使用 `VIEW SERVER STATE`。
- SQL Server 2022日志读取显式启用后，模板增加 `VIEW ANY ERROR LOG`、master中的用户映射以及 `sys.xp_readerrorlog` 的 EXECUTE 授权。这覆盖已遇到的2022 RTM权限差异，仍需用实际服务身份验证。
- 2019及以前版本的 Error Log 权限需单独审核。模板不自动授予 `sysadmin`、`securityadmin`，也不授予业务表写权限。

启用备份采集后，模板在SQL Server 2022增加 `VIEW SERVER SECURITY STATE`，在msdb映射用户并授予 `backupset`、`sysjobs`、`sysjobsteps`、`sysjobhistory`、`sysjobactivity`、`syssessions`、`sysjobschedules`、`sysschedules` 的SELECT权限，不授予作业执行权限。直接读取sysjobsteps意味着该域身份能查看作业命令，Agent不上传这些命令；如需改用更窄的签名过程接口，需同步适配Agent固定查询。

先确认 SQL 的实际监听端口、TCP启用、域认证和证书配置，再安装服务。仅使用示例配置不能自动知道客户的 SQL 节点。

### 6.2 推荐方式 使用接入码登记后审批

1. 管理员登录 Portal，在“接入配置”创建短期接入码，下载对应 Agent 配置和接入码文件。确认使用限制及有效期。
2. 在 Windows 节点解压 Agent 包到例如 `C:\Deploy\DBMonitor-1.2.3`，在该目录打开管理员64位 Windows PowerShell。把配置和接入码放入此目录。
3. 先检查网络和程序版本，然后安装；示例文件名需替换为实际下载名称。

解压前，在下载目录使用 `Get-FileHash .\DBMonitor-Agent-v1.2.3-win-x64.zip -Algorithm SHA256`，与可信交付的 `SHA256SUMS.txt` 对应值核对。仅从可验证来源取得安装包和配置。

```powershell
Test-NetConnection monitor.example -Port 10081
.\app\DBMonitor.Agent.exe --version
$credential = Get-Credential 'CONTOSO\dbmonitor-svc'
.\Install-WindowsAgent.ps1 -ConfigFile .\agent.json `
  -EnrollmentCodeFile .\enrollment.code `
  -ServiceCredential $credential
Get-Service DBMonitor.Agent
```

程序版本应为1.2.0，服务应运行。安装器生成新的 Agent 身份和独立设备令牌。连接成功后，Portal 的待审批列表出现申请；管理员核对节点名和身份后批准，再绑定监控对象。批准前不采集入库。网络不通、服务未启动或接入码过期时，不会出现可批准的新申请。

### 6.3 手工登记方式 使用设备令牌

如果已在 Portal 手工登记 Agent 并下载对应配置和令牌，使用另一条命令：

```powershell
.\Install-WindowsAgent.ps1 -ConfigFile .\agent.json `
  -TokenFile .\collector.token `
  -ServiceCredential $credential
```

`.code` 是短期接入码，用于新 Agent 登记审批；`.token` 是与指定 Agent 身份对应的长期设备凭据。两者不能互换，安装时只能指定其中一个参数。不能把某个节点的令牌复制给另一个节点作为新身份。后缀和文件名可以不同，以 Portal 下载用途和参数为准。

### 6.4 安装路径与检查

Agent程序默认在 `C:\Program Files\DBMonitor\Agent`，配置和令牌在 `C:\ProgramData\DBMonitor\Agent`，日志与缓存位于其中的 `data`。自定义数据路径以 `agent.json` 为准。安装包不要解压在这两个运行目录中。

```powershell
& 'C:\Program Files\DBMonitor\Agent\DBMonitor.Agent.exe' --version
& 'C:\Program Files\DBMonitor\Agent\DBMonitor.Agent.exe' `
  --config 'C:\ProgramData\DBMonitor\Agent\agent.json' --validate-config
Get-CimInstance Win32_Service -Filter "Name='DBMonitor.Agent'" |
  Select-Object Name,State,StartMode,StartName
```

配置验证只检查格式和兼容性，不代表 SQL 或 Receiver 已连接。还须在 Portal 核对心跳、查询结果、日志覆盖和实时采样。配置同步通常约一分钟，元信息最长约五分钟；持续失败时检查日志，不无限等待。

## 7 新增实例和 Always On 集群

先登记并批准 Agent，再在接入配置中新增实际 SQL 实例。填写名称、环境、节点 DNS或IP、实际端口、连接数据库、采集 Agent 和首选来源。使用Windows域认证时，实际权限来自执行查询的 Agent 服务账号。

| 监控对象 | 示例端点 | 类型 | 说明 |
|---|---|---|---|
| 节点A实例 | sql01.example:1433 | 实例 | 必须指向节点A实际SQL实例 |
| 节点B实例 | sql02.example:1433 | 实例 | 必须指向节点B实际SQL实例 |
| AG连接入口 | ag-listener.example:3433 | Listener | 仅填写实际发布的Listener端口 |

不要把两个物理实例都填成同一个 Listener IP，否则会重复采集当前连接落点并混淆 AG 展示。集群信息从实际实例元数据发现，多个 AG 在“集群与复制”中分组展示；不通过多建同名对象来模拟多个 AG。

云环境若 Listener 需要负载均衡器，还必须完成负载均衡规则、后端探测和节点配置。仅在 SQL 中把 Listener 端口设为3433，不等于网络已发布3433。两节点连接和Listener连接分别验证。

将相同对象绑定到主备两个 Agent 时，两个 Agent 都应能访问该对象，并具有相应SQL权限。可在测试窗口停一个 Agent 服务验证另一来源接管；不要用关闭生产SQL节点作为首次接入检查。

## 8 已有环境升级

### 8.1 按实际组件决定升级范围

| 当前实际组件 | 本次操作 |
|---|---|
| Portal/Receiver/Agent 为1.1.0，或Receiver/Agent为1.1.1 | 先升级Portal到1.2.2及Receiver到1.1.5，再逐节点升级Agent到1.2.0 |
| Portal为1.1.5至1.1.8，Receiver/Agent为1.1.5 | 升级Portal到1.2.2和Agent到1.2.0，Receiver不变；补备份权限 |
| Portal1.2.0或1.2.1，Receiver1.1.5，Agent1.2.0 | 仅升级Portal到1.2.2；不重装Agent |
| Portal1.2.2，Receiver1.1.5，Agent1.2.0 | 程序无需升级，可更新文档及后续新节点下载包 |
| 自定义版本、路径或其他混合组合 | 逐组件核对健康接口及Agent版本，只升级低于本包目标的组件；更新版本不降级 |

下文是标准安装器布局的维护步骤。开始前记录实际版本、安装目录、服务身份、许可证安装标识、对象数量、规则及通知设置；查看 `installation.json`、`systemctl cat` 和 `systemctl show`，核对是否存在自定义环境变量或 drop-in。不要将安装记录中的旧发行号当作当前程序版本。

### 8.2 生成完整一致性备份

安排短暂停服窗口，确认备份盘容量能容纳应用、全部数据和新程序。下列命令在新 Server 包目录执行，输出文件必须不存在；自定义路径使用 `--installation` 指向实际安装记录。

```bash
sudo install -d -m 700 /var/backups/dbmonitor
sudo python3 ./backup-server.py \
  --installation /etc/dbmonitor/installation.json \
  --output /var/backups/dbmonitor/pre-1.2.3-20261111.tar.gz
sudo tar -tzf /var/backups/dbmonitor/pre-1.2.3-20261111.tar.gz
```

备份脚本短暂停止两个服务，保存app、config、data、systemd四部分，再恢复原先运行的服务。确认归档可读，并另行备份 `systemctl cat` 显示的 drop-in、自定义环境文件和外部挂载数据；默认脚本不自动收集这些外部文件。备份含凭据和私钥，按机密保管。

### 8.3 替换需要升级的 Server 程序

下列块仅适用于标准路径及默认服务名。将 `PARTS=portal` 用于只升级Portal；旧Receiver也需要升级时改为 `PARTS="portal receiver"`。如果各组件已达到目标版本，跳过本节。先完成上节完整备份；在包目录中执行，任何错误都停止后续操作。

```bash
set -e
PARTS=portal
STAMP=$(date +%Y%m%d-%H%M%S)
APPROOT=/opt/dbmonitor
# 全部检查和复制成功后再停止服务
for component in $PARTS; do
  sudo test -d "$APPROOT/$component"
  sudo test ! -e "$APPROOT/$component.new-$STAMP"
  sudo test ! -e "$APPROOT/$component.before-$STAMP"
  sudo cp -a "app/$component" "$APPROOT/$component.new-$STAMP"
  sudo chown -R root:dbmonitor-data "$APPROOT/$component.new-$STAMP"
  sudo chmod -R u=rwX,g=rX,o= "$APPROOT/$component.new-$STAMP"
done
printf '%s\n' "$STAMP"
sudo systemctl stop dbmonitor-portal dbmonitor-receiver
for component in $PARTS; do
  sudo mv "$APPROOT/$component" "$APPROOT/$component.before-$STAMP"
  sudo mv "$APPROOT/$component.new-$STAMP" "$APPROOT/$component"
done
sudo systemctl start dbmonitor-receiver dbmonitor-portal
```

该过程只替换所选应用目录，保留用户、规则、监控数据、服务身份、TLS和许可证。首次启动会执行所跨版本已有的数据迁移：1.2.0增加备份表和八条缺失规则，1.2.1增加邮件材料/诊断表及配置版本；不覆盖原规则或通知开关。相对Portal1.2.2无新增迁移。若中途出错，按第10章恢复程序，不能改用首次安装脚本。记录输出的STAMP用于回退。命令不自动回滚，中途失败时服务可能保持停止；按第10章恢复。程序暂存和重命名使用同一文件系统，完整归档备份可放独立备份盘。

`installation.json` 保留首次安装来源，可仍为1.1.0或1.1.5。另建运维升级记录，填写时间、前后组件版本、备份位置、操作者和验收结果，不手工把所有版本字段改成1.2.3。

### 8.4 更新 Portal 提供的 Agent 下载包

程序组合未变时也可按需更新下载包，让后续新节点取得本次脚本和文档。标准布局使用：

```bash
sudo install -o dbmonitor-portal -g dbmonitor-data -m 600 \
  distributions/windows-agent.zip \
  /var/lib/dbmonitor/portal/distributions/windows-agent.zip
sudo install -o dbmonitor-portal -g dbmonitor-data -m 600 \
  distributions/onboarding.md \
  /var/lib/dbmonitor/portal/distributions/onboarding.md
```

更新下载包不会自动推送或重装已运行 Agent。自定义服务身份和数据目录须替换为真实值；更新前保留旧的两个文件以便回退。

### 8.5 逐节点升级旧 Agent

确认Server已达到目标版本、健康接口正常，再处理尚未达到1.2.0的Agent。不要使用接入码重建原Agent，也不要卸载。建议先升级一个节点验证，然后升级另一个。

```powershell
.\app\DBMonitor.Agent.exe --version
.\Upgrade-WindowsAgent.ps1
Get-Service DBMonitor.Agent
& 'C:\Program Files\DBMonitor\Agent\DBMonitor.Agent.exe' --version
```

使用管理员64位 Windows PowerShell。脚本适用于默认程序/配置路径，备份原程序到 `C:\ProgramData\DBMonitor\Agent-Backups\时间戳`，保留原服务账号、配置、令牌和队列，验证配置后恢复原运行状态；原服务停止时不会自动启动。升级前还应单独保存配置、令牌和数据目录，升级脚本的备份主要是程序，不是完整灾备。

Agent 1.2.0包含分层采集、日志及备份通道，不需要为了匹配发行号再次安装。按第6章在每个物理实例补齐所需只读权限，确认Error Log、XEL及四组备份覆盖。Agent1.1.5仍可上传性能，但没有备份采集，不能仅升级Portal就验收备份功能。

### 8.6 非标准与早期试点布局

没有标准 `installation.json`、服务名为 `dbmonitor-pilot`，或程序在 `/home/...` 时，不执行上面的默认路径命令，不运行首次安装器补一个安装记录。先记录 `systemctl cat` 中的 ExecStart、配置环境变量、数据路径、User/Group及读写权限。

早期试点可能将Portal程序放在 `/home/monitorops/dbmonitor-portal/app`，配置在其config子目录，状态在state子目录；Receiver程序位于 `/home/monitorops/dbmonitor-pilot/app`，配置在config、采样在data，共享控制库在 `/home/monitorops/dbmonitor-control`。这些只是需核对的既有布局示例，不能用于新客户直接照抄。

如果目录是bind mount，先用 `findmnt -T 实际目录` 核对来源；暂存及重命名必须在挂载背后的同一实际数据盘路径进行。保留fstab与systemd挂载依赖，不把挂载入口当作冗余副本删除。

对实际发现的每个目录和服务文件做一致性备份后，只替换选定程序，保持原属主、权限、配置引用和服务名；Portal下载包位置由其 `stateDirectory` 决定。健康校验使用现场实际DNS/证书。没有核对完整映射时保留现状，先在隔离环境演练。

## 9 安装和升级验收

记录各项结果及检查时间，不把健康接口正常作为全部功能验收。

| 检查项 | 通过条件 |
|---|---|
| 版本与进程 | Portal1.2.2、Receiver1.1.5，Agent1.2.0，服务运行且开机启动 |
| 身份与配置 | 原账号可登录，角色、对象、规则、通知和许可证身份保留 |
| 网络和TLS | 浏览器8443可达，Agent10081可达，证书名称和指纹正确 |
| SQL采集 | 每个物理实例连接成功，查询状态正常，新鲜样本持续推进 |
| AG | 物理节点、角色、同步状态与实际一致，Listener单独验证 |
| 分层采集 | Agent显示15秒性能、60秒状态、300秒元信息或实际状态配置 |
| 日志来源 | Error Log和system_health/XEL成功或明确说明权限/覆盖缺口 |
| 告警诊断 | 有权限账号可读SQL、客户端等已有内容，导出包含覆盖说明 |
| 阅读状态 | 展开日志等待至少25秒不收起，刷新证据保持位置 |
| 备份覆盖和策略 | 四项覆盖正常，作业与实际一致；未核对计划前策略保持关闭 |
| 邮件配置 | 原开关与凭据保留；多配置可保存，连接诊断通过；实际发信另行验收 |
| 历史和趋势 | 历史告警日期查询正常；按实际数据量验证1/4/24小时趋势 |

仅在获准的测试数据库执行有上限的死锁或写入验证，不通过伪造833错误证明磁盘超时。告警数、死锁事件数和通知发送次数是不同统计口径。查看同步线索不等于已经确定根因。

## 10 备份与回退

日常备份继续使用 `backup-server.py`，输出新的绝对文件名。定期演练恢复，保存配置、数据、服务文件、授权身份及目录属主权限。对SQLite做文件复制备份时应停服务或使用一致性备份方式，不能只复制正在写入的.db而遗漏WAL。

回退取决于实际旧Portal版本，不能只看安装包编号。

| 回退目标 | 数据处理 |
|---|---|
| Portal1.2.1 | 与1.2.2无数据结构差异，可以只恢复旧应用及权限 |
| Portal1.2.0 | 必须恢复引入多邮件功能之前的alerts.db及匹配保护密钥；新配置JSON不能交给旧发送代码 |
| Portal1.1.8或更早 | 还需恢复新增备份表与八类规则之前的alerts.db；更旧协议同时核对Receiver和Agent兼容 |

只退到1.2.1的标准路径示例：将STAMP替换为第8章实际记录值，将留存目录改成新的唯一名称。仅在确认备份确为1.2.1时执行：

```bash
set -e
STAMP=REPLACE_WITH_RECORDED_TIMESTAMP
sudo test -d "/opt/dbmonitor/portal.before-$STAMP"
sudo test ! -e "/opt/dbmonitor/portal.failed-$STAMP"
sudo systemctl stop dbmonitor-portal
sudo mv /opt/dbmonitor/portal "/opt/dbmonitor/portal.failed-$STAMP"
sudo mv "/opt/dbmonitor/portal.before-$STAMP" /opt/dbmonitor/portal
sudo systemctl start dbmonitor-portal
```

退到1.2.0或更早时，先停止Portal，保留升级后的应用和告警状态，再恢复匹配的旧程序与alerts.db。旧db不能与新 `-wal` / `-shm` 混用，整个SQLite一致性集合应先隔离留存再还原。保护密钥、目录权限和服务身份须匹配；丢失密钥会使已有邮件密文无法解密。恢复后不包含备份时点之后的告警/通知状态，需留存供排查。旧队列恢复前核对投递记录，避免重复处理原排队通知。

从1.1.0/1.1.1等升级到本次组合时涉及新增存储表与日志能力，整套回退应先停止或回退新Agent，再回退Server，避免新Agent继续向旧Receiver上传新日志。不要删除新日志缓存来强行恢复。

完整恢复按以下顺序执行：先另存升级后的应用、配置及数据；停止相关服务；在独立临时目录展开备份；核对归档内app/config/data/systemd与目标映射；由管理员恢复整个一致性时点及原权限；恢复额外drop-in并daemon-reload；启动Receiver再启动Portal，最后恢复Agent。完整恢复会回到备份时点，新产生的数据须事先保留。不要直接在根目录盲目解压归档。

Windows Agent自动升级失败时会尝试恢复原程序；手工回退应先停止服务，将本次程序另外保留，再恢复对应时间戳备份，保持 `C:\ProgramData\DBMonitor\Agent` 的配置和身份。然后核对实际版本、服务身份、队列及接收端兼容性。

## 11 卸载与重新接入

### 11.1 Ubuntu

从独立解压的Server包目录执行。先做完整备份，标准安装可以先预览：

```bash
sudo bash ./uninstall.sh --dry-run
sudo bash ./uninstall.sh
```

默认卸载服务和程序，保留配置、用户、采样、告警、日志及许可证身份。自定义标准安装传入 `--installation`；早期试点或有本地服务覆盖项时脚本可能停止，需要按实际布局维护，不能强行删除。

确实永久撤销这套安装且备份完成时，才使用：

```bash
sudo bash ./uninstall.sh --purge --confirm-purge dbmonitor
```

确认值为实际服务前缀。该操作删除本地凭据、历史数据和许可证安装身份；不用于升级或重置试用期。系统服务账号、外部备份、系统journal和业务SQL数据库不由脚本清除。

### 11.2 Windows

```powershell
.\Uninstall-WindowsAgent.ps1 -WhatIf
.\Uninstall-WindowsAgent.ps1
```

默认保留配置、令牌、日志和缓存，因此首次安装脚本随后会拒绝覆盖这些目录。恢复原Agent应使用原身份和备份；不是再下载新接入码。

若明确要用新身份重新接入，先备份原目录，在Portal处理旧Agent及其监控绑定，再预览和执行清除：

```powershell
.\Uninstall-WindowsAgent.ps1 -Purge `
  -ConfirmPurge DBMonitor.Agent -WhatIf
.\Uninstall-WindowsAgent.ps1 -Purge `
  -ConfirmPurge DBMonitor.Agent
```

清除后按第6章创建新接入码、安装新Agent并审批。Portal删除或停用Agent不会远程卸载Windows服务，Windows卸载也不会自动删除Portal历史。

## 12 日志排查与日常使用

### 12.1 常见问题

| 现象 | 优先检查 |
|---|---|
| 安装很久没有待审批申请 | DBMonitor.Agent服务、10081连通性、HTTPS证书、接入码有效期 |
| 卸载后重装提示目录已存在 | 默认卸载保留状态，先决定恢复原身份还是明确清除后新接入 |
| SQL连接失败 | 节点地址/端口、服务域身份、SQL登录和TLS；不是Portal登录密码 |
| 出现重复AG或节点 | 两个实例是否误填同一Listener地址，是否重复监控对象 |
| Error Log权限不足 | 2022日志权限、master用户映射、xp_readerrorlog执行权限及实际服务身份 |
| 服务器重启后采样过期 | 两个服务开机启动、10081网络、Agent队列、上传日志和系统时间 |
| 24小时趋势返回服务错误 | 核对实际Portal版本，查看request_failed/OOM、并发请求、服务资源和数据量 |
| 备份一直为空或未知 | 每个物理副本msdb权限、Agent版本、四项采集覆盖、SQL Agent服务及实际作业 |
| 默认邮件显示未启用 | 名称后为状态；通知配置的告警策略中勾选启用自动通知并保存 |

Ubuntu先看systemd与应用日志：

```bash
sudo journalctl -u dbmonitor-portal -u dbmonitor-receiver \
  --since '-15 minutes' --no-pager
sudo systemctl show dbmonitor-portal \
  -p MemoryCurrent -p MemoryPeak -p MemoryMax
```

标准Portal日志在 `/var/lib/dbmonitor/portal/logs`，Receiver日志按其数据目录下的logs检查；Agent日志在 `data/logs`。Portal接入配置提供组件诊断日志查询。常见代码有 `sql_connect_failed`、`sql_query_failed`、`database_log_read_failed`、`database_log_upload_failed`、`receiver_unavailable`、`spool_capacity_exceeded`、`incident_diagnosis_failed` 和 `request_failed`。

### 12.2 告警与关联诊断

在告警中心选择最近一个月或自定义日期，按实例和规则查询；点击“查看”，再打开“关联诊断”。先读来源覆盖，再按事件时间对照指标、SQL及客户端。直接证据和同期线索区别展示；权限不足、截断或覆盖缺口不等于没有数据库错误。

关联诊断阅读时保持当前内容，后台继续采集；需要最新日志点击“刷新证据”。同名日志按唯一标识保留展开。原始性能数据保留7天，超过保留期只能查看已归档的有限告警诊断内容。

### 12.3 用户 通知与授权

使用Portal本地账号与角色/对象范围权限；AD/企业单点登录尚未交付。诊断详情包含SQL与客户端等敏感信息，查看和导出需要相应权限并记录审计。建议配置MFA并保管恢复码。

进入“告警中心 → 通知配置”，选择M365 Graph、全球版SMTP OAuth、Exchange、网易或通用SMTP，填写连接、发件人与收件人。保存后先“检查连接（不发邮件）”，再由管理员确认收件人发送测试邮件，最终到邮箱核对。准备启用时在“告警策略”中勾选“启用自动通知”并保存。标题“默认邮件 · 未启用”表示配置名称和开关状态；填写参数本身不会开启自动发信。完整接入及权限见同包《使用手册》第7章。

备份监控在“实例与数据库 → 备份监控”。四项覆盖正常后选择实际SQL Agent备份作业，核对全量168小时、差异24小时、日志30分钟的默认周期及宽限，再显式启用本实例备份告警。默认策略关闭；周期与告警次数属于两个独立配置。作业成功不能证明备份文件可恢复，仍需恢复演练。

部署后有一个自然月试用期。管理员从右上角“我的账号”的授权区域查看安装请求与授权状态，离线向授权签发方提供请求，取得匹配的 `.lic` 后导入。普通账号不能导入。签发私钥由发行方保管且不在安装包内，升级和迁移需保留原授权安装身份；迁移导致绑定变化时联系签发方处理。

### 12.4 交付边界

本包包含Portal1.1.8的24小时趋势修复、1.2.0备份监控和1.2.1/1.2.2多邮件配置。Oracle/MySQL采集、巡检报告、Windows Event Log、应用日志、自动根因分析及AD/SSO不在交付范围。其他数据库版本、自定义邮件服务、客户域策略及实际AG切换须现场验收；本次安装介质组装不自动更新在线环境。

Agent通过SQL查询动态读取Error Log和system_health目标路径，不依赖C盘或测试环境目录。SQL服务账号需能读取该路径；Agent当前对XEL文件名仍有system_health前缀限制，改成其他前缀时可能无法读取。优先使用system_health原文件命名，并通过来源覆盖检查确认，不能将“未采到”解释为“没有发生”。

## 13 现场交接记录

交接时填写部署日期、负责人、发行包哈希、实际组件版本、服务及数据路径、磁盘挂载、资源配置、备份位置和恢复演练结果。另存网络矩阵、对象清单、SQL授权范围、AG副本覆盖、通知测试结果与未完成项。账号密码、令牌和私钥使用客户指定的凭据交接渠道，不写进一般报告。

部署验收以第9章结果和客户实际环境为准。本次交付附有离线包验证记录，不能代替现场安装、域认证、真实邮件送达或容量验收。
