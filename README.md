# DB Monitor

中文数据库监控平台，产品所有权归 **四川长虹佳华信息产品有限责任公司** 所有。

当前实现 SQL Server 的 Windows 域认证采集、Always On、性能趋势、告警及关联诊断、SQL Server Agent 备份作业监控。Oracle / MySQL、巡检报告、AD / 企业单点登录仍为扩展设计，尚未交付。

本仓库为经过脱敏的源码快照，不包含客户环境配置、账户密码、私钥、令牌、运行数据库、现场日志或安装包。公开源码不代表授予开源许可，权利声明见 [NOTICE.txt](NOTICE.txt)。

当前本地开发分支新增 **MySQL Monitoring Adapter Demo**，尚未正式发行，不改变下述历史交付版本。已打通 Windows Agent、HTTPS Receiver、Portal 展示与经典复制告警；启动、凭据配置、验证范围和五分钟演示见 [MySQL Demo 开发说明](docs/mysql-demo.md)。

## 当前版本

| 项目 | 版本 |
|---|---|
| 最近完整安装介质 | 1.2.3 |
| Portal | 1.2.2 |
| Receiver | 1.1.5 |
| Windows Agent | 1.2.0 |
| 最近使用手册 | 1.2.5（仅文档） |

2026-11-22 上传源码没有发布新软件版本，也没有升级在线服务。组件版本来自 [release/Version.props](release/Version.props)。历史安装包、签名和验收原始记录由产品方单独保存，不在本仓库中重新生成。

## 目录

| 目录 | 内容 |
|---|---|
| src | Agent、Receiver、Portal、公共契约、存储与离线授权 |
| config | 示例配置，不含实际连接信息 |
| scripts | Windows Agent 安装、开发构建、SQL 只读权限与诊断脚本 |
| release/templates | Server 安装备份卸载、Agent 升级卸载模板 |
| tests | 使用本地临时数据的回归检查；死锁夹具为人工合成 |
| tools | 授权签发工具源码与受控负载测试工具 |
| docs | 脱敏设计、部署和使用说明参考副本 |

## 构建

安装 **.NET SDK 10.0.402**（见 global.json）。构建需要从 NuGet 获取依赖；离线构建须提前准备对应包缓存。Windows 授权签发界面需要 Windows 桌面 SDK。

```powershell
dotnet build src/DBMonitor.Portal -c Release
dotnet build src/DBMonitor.Receiver -c Release
dotnet build src/DBMonitor.Agent -c Release
dotnet build tools/DBMonitor.LicenseIssuer -c Release
```

生成开发用程序文件：

```powershell
dotnet publish src/DBMonitor.Portal -c Release -r linux-x64 --self-contained true -o artifacts/dev/portal
dotnet publish src/DBMonitor.Receiver -c Release -r linux-x64 --self-contained true -o artifacts/dev/receiver
dotnet publish src/DBMonitor.Agent -c Release -r win-x64 --self-contained true -o artifacts/dev/agent
```

这些命令只生成程序文件，不会自动配置服务、证书和运行身份，也不构成正式安装介质。Windows Agent 开发包可通过 scripts/Publish-Agent.ps1 构建。正式交付应使用新版本、完整手册及实际验证记录；release/build-packages.py 的历史复用功能依赖内部冻结档案，本仓库不提供这些档案。

从仓库根目录运行本地回归检查（不会对真实 SQL 实例施压或发送真实邮件）：

```powershell
Get-ChildItem tests -Filter *.csproj -Recurse | ForEach-Object {
    dotnet run --project $_.FullName -c Release
    if ($LASTEXITCODE -ne 0) { throw "Check failed: $($_.Name)" }
}
```

负载测试工具会写入 SQL 数据库，须阅读各工具说明、修改示例身份并获得对应测试环境授权后显式执行。此次源码发布不执行这些工具。

## 部署与使用

Ubuntu 上的 Portal 默认使用 HTTPS 8443，Receiver 使用 HTTPS 10081；Windows Agent 以域服务身份查询各 SQL 节点，主动向 Receiver 上报。建议使用 gMSA。配置实例节点和 Listener 时应使用实际端点，并在 Portal 审批新 Agent。

- [安装、升级、回退与卸载参考](docs/install-deploy-1.2.3.md)
- [使用手册：含 M365 和 gMSA 详细步骤](docs/delivery-1.2.5/使用手册.md)
- [手册版本记录](docs/manual-history.md)
- [版本管理](docs/versioning.md)与[更新记录](CHANGELOG.md)
- [源码脱敏与发布范围](docs/source-publication.md)

文档中的地址、域名、账户及拓扑标识已替换为示例。参考副本不是新的正式手册交付；正式客户安装包及 Word/PDF 需从产品交付渠道取得。部署前请按支持矩阵和现场条件验收。
