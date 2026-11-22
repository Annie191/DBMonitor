# DB Monitor Agent 接入速查

> GitHub 脱敏参考副本（2026-11-22）：部署标识已替换为示例，内部实测附件不公开。此副本不是新的正式手册交付，原版本与验收边界保持不变。

发行包 v1.2.3，Agent 程序 1.2.0。完整部署、升级与回退见同包安装部署与升级手册。

## 新节点接入

1. 确认 Windows Server x64、域服务身份和SQL权限。每个AG物理节点建议各装一个Agent，所有绑定目标都应可达。
2. 在Portal“接入配置”创建短期接入码，下载配置和接入码文件。不要使用其他节点的设备令牌。
3. 解压Agent包，在包目录打开管理员64位 Windows PowerShell。
4. 检查10081网络及TLS，安装后回Portal待审批列表核对并批准，再绑定SQL对象。

```powershell
Test-NetConnection monitor.example -Port 10081
$credential = Get-Credential 'CONTOSO\dbmonitor-svc'
.\Install-WindowsAgent.ps1 -ConfigFile .\agent.json `
  -EnrollmentCodeFile .\enrollment.code `
  -ServiceCredential $credential
Get-Service DBMonitor.Agent
```

所有地址、账号和文件名均为占位示例，替换为实际下载配置。接入码过期、服务未运行、10081网络或TLS失败时，不会出现待审批请求。

## 两种文件不能互换

| 方式 | 文件用途 | 安装参数 |
|---|---|---|
| 新Agent登记后审批 | 短期接入码，安装器生成独立身份和设备令牌 | -EnrollmentCodeFile |
| Portal已手工登记 | 与指定Agent身份配套的设备令牌和配置 | -TokenFile |

只能选择一个参数。已有Agent升级不使用这两个参数，保留原身份。

## 旧 Agent 升级

先确认Portal已达到1.2.2、Receiver已达到1.1.5，并在各物理SQL实例补齐日志和备份权限。Agent程序低于1.2.0时，从新包运行：

```powershell
.\Upgrade-WindowsAgent.ps1
& 'C:\Program Files\DBMonitor\Agent\DBMonitor.Agent.exe' --version
```

输出应为1.2.0。Agent已为1.2.0时无需重复安装。升级不卸载；脚本备份程序，完整配置/令牌/缓存需另外备份。自定义路径不直接套用默认脚本。

## 验收与排查

确认心跳版本、性能15秒/状态默认60秒/元信息300秒、新鲜采样以及Error Log、XEL和四项备份来源覆盖。配置校验成功不等于网络或SQL连接成功。

默认日志在 `C:\ProgramData\DBMonitor\Agent\data\logs`。默认卸载保留配置和令牌，因此首次安装会拒绝覆盖；若需新身份，按完整手册备份、清除旧状态、重新登记和审批。

实例应指向物理SQL节点，Listener单独作为连接入口配置。不能把多个节点全部指向同一个Listener。
