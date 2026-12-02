# 2026-12-03 最新部署全模块开发验收

本轮实际执行 **906项检查，通过906项，失败0项；另有24项Linux专用卸载检查因环境不满足而跳过**。这些数量只来自本轮程序输出，不累加以前各轮结果。静态语法、构建、部署与状态保留核对另行列示，不重复计入906项。

这是本地Windows开发Demo验收，不是生产、客户现场或正式安装介质验收。

## 部署与状态保留

- 产品代码基线：`4dd5252813bd9d9e085eab43ef720c83e93147d1`，分支`demo/mysql-adapter`。本轮新增测试和报告，不改动产品运行代码或正式版本。
- 使用.NET SDK 10.0.402；先备份配置、身份、凭据及SQLite，再执行Stop-MySqlDemo.ps1和Start-MySqlDemo.ps1 -Initialize，重新构建并启动Agent、Receiver、Portal、MySqlDemo。现有MySQL数据目录继续使用，没有重新初始化、轮换身份或重置许可。
- 上述四个Release构建零警告、零错误；tools下全部7个工具项目也通过隔离Release构建，零警告、零错误。负载工具仅构建，没有对数据库运行压力测试。
- 通过信任本地CA的HTTPS读取Portal实际提供的24个HTML/JavaScript/CSS文件，与当前源文件逐字节核对一致。记录三个运行组件的路径、PID和DLL SHA256；故障测试记录的DLL哈希与部署记录一致。
- 部署前后配置文件、设备令牌、证书、许可安装密钥、MySQL数据目录身份和正式监控凭据引用的哈希一致；目标、代理列表及绑定未变，历史事件/采样数量未减少。配置Revision和登录/诊断/故障审计可因本轮正常操作增长。
- 最终Agent、Receiver、Portal均从预期路径运行；副本I/O=Yes、SQL=Yes、延迟0秒、两个复制错误号均0，两条复制告警均已恢复。

## 模块回归：661项

19套检查均使用本轮源码、隔离编译输出，退出码全部为0。数据库业务边界主要使用合成快照、临时SQLite、模拟查询会话或本机测试服务；不把这些结果视为真实SQL Server验收。

| 检查程序 | 通过数 | 主要范围 |
|---|---:|---|
| AccessChecks | 25 | 角色、实例/环境范围、字段投影、诊断权限 |
| AgentChecks | 32 | 配置同步、缓存、采样、上传与ACK |
| AlertChecks | 40 | 规则、事件、连续采样触发与恢复 |
| BackupChecks | 71 | 备份时效、作业、运行状态、历史及策略 |
| CapacityChecks | 15 | 容量与磁盘指标边界 |
| CollectorDeletionChecks | 29 | 删除代理、绑定与状态保留 |
| ContextChecks | 13 | 会话及SQL诊断上下文 |
| DiagnosisChecks | 30 | 日志、死锁证据及关联边界 |
| EngineCapabilityChecks | 40 | 能力声明、回退、最终全部绑定及审批事务 |
| EnrollmentChecks | 40 | 接入登记、审批、令牌与许可约束 |
| FleetChecks | 22 | 多代理选源、去重及目标身份 |
| HistoryChecks | 35 | 历史、速率与采样间隔 |
| LayeredChecks | 50 | 分层采集、预算、缓存及退化 |
| LegacyRollbackChecks | 28 | 冻结的真正旧Runner源码、缓存回退及Revision失效 |
| LicenseChecks | 39 | 许可、时钟、额度、安装身份与暂停 |
| LicenseIssuerChecks | 12 | 离线许可签发与校验 |
| MailChecks | 50 | 本机测试SMTP/TLS、认证、投递与失败处理 |
| MySqlChecks | 71 | 五组查询、版本、TLS、QPS、权限、UNKNOWN及两条复制规则 |
| OverviewChecks | 19 | 摘要、完整活动清单、规则和权限过滤 |
| **合计** | **661** | |

邮件回归使用本机测试服务，没有发送外部邮件或短信。旧Runner回归编译的是冻结历史源码，不代表历史Windows安装介质或Windows服务回退已经验收。

## 部署后的页面、接口和真实链路：210项

| 程序 | 通过数 | 数据来源与操作 |
|---|---:|---|
| MySqlDemo check-live | 10 | 真实双实例TLS五组采集、能力协商、AgentRunner至Receiver持久化ACK、重复ACK、伪造引擎拒绝、缺失凭据/错误密码/不可信CA拒绝 |
| check_agent_engines.py | 28 | 真实Receiver/Portal能力API；创建并最终删除一个未绑定临时Agent，其余页面代理使用响应夹具 |
| check_mysql_portal_polish.py | 34 | 登录实际Demo，页面及规则控件、双引擎、五组查询、手机布局；复制边界使用内存快照 |
| check_mysql_unknown_checks.py | 21 | 浏览器响应夹具：UNKNOWN、缺失查询、错误、历史告警并存及手机展示 |
| check_mysql_active_checks.py | 20 | 浏览器响应夹具：活动清单、权限、恢复、旧Server及覆盖提示一致性 |
| check_target_engine_form.py | 16 | 浏览器合成目标与被拦截的保存载荷：类型锁定、凭据/连接参数保留、草稿返回及8.x范围 |
| check_mysql_demo.py | 13 | 真实快照、QPS、表单、手机、SQL线程停止与恢复；复用既有停用探针，未重复创建 |
| check_portal_modules_live.py（新增） | 48 | 不覆盖静态资源或服务端响应，直接检查部署后的20个读取API、13个页面、告警/权限子页、许可/会话、手机宽度及登录退出 |
| check_mysql_replication_live.py | 20 | 最新部署下真实停止线程、真实延迟、UNKNOWN保持和两次独立健康采样恢复 |
| **合计** | **210** | 含真实链路10项及浏览器/故障200项 |

页面回归中使用响应夹具的脚本仍明确属于合成边界验证；部署一致性及新增全模块检查则直接读取已部署文件和真实API。新增脚本阻止页面请求配置写入、密码/MFA修改、许可导入或通知发送，允许登录、退出及只读权限计算。20个读取API均返回可解析JSON，所有页面无JavaScript异常或HTTP 5xx。

实际查看了本轮账号/许可页和真实延迟活动检查页截图。新增全模块脚本运行方式与现有浏览器脚本一致：

```powershell
$env:PYTHONPATH = (Resolve-Path .local/browser-python).Path
$env:PYTHONIOENCODING = 'utf-8'
python tests/check_portal_modules_live.py
```

## 真实故障证据

专项故障时间为 **2026-12-03 02:10:28至02:13:58（Asia/Shanghai）**。使用现有Windows MySQL Community 8.4.7主从，固定127.0.0.1:23306/23307和既有演示探针表，未改变60秒阈值或两次恢复采样配置。

| 阶段 | 实际结果 |
|---|---|
| 初始健康 | 两线程Yes，延迟0，无活动复制告警 |
| STOP REPLICA SQL_THREAD | SQL线程No，延迟NULL；线程告警详情“延迟=未知”，两次停止观测未触发延迟告警 |
| 线程恢复 | 02:11:10.014为第一个健康采样，告警保留；02:11:25.040第二个独立健康采样后恢复 |
| 制造实际延迟 | 副本演示探针表短时锁定，主库提交一次探针增量；线程均Yes，02:12:40延迟68秒、02:12:55延迟83秒，连续超过60秒后仅触发延迟告警 |
| 页面核对 | 首页及当前检查显示服务端延迟incident，未在浏览器重算阈值 |
| UNKNOWN保持 | 释放探针锁后再次停止SQL线程，连续两次NULL观测没有恢复已有延迟告警 |
| 延迟恢复 | 02:13:40.074第一个健康采样仍保留告警；02:13:55.087第二个独立健康采样后恢复 |
| 清理与最终状态 | 探针锁进程正常退出，无残留锁助手；线程已启动，延迟0，两条告警恢复，当前检查移除已恢复事件 |

故障脚本使用真实Portal API和只读SQLite观察告警条件及事件，不合成采样、不直接修改告警数据库。原始逐次观测、规则配置、DLL哈希及恢复时间保存在本轮本地报告，未提交数据库或运行秘密。

## 升级卸载及静态检查

- Windows升级隔离检查13项、卸载隔离检查22项，共35项通过；使用隔离文件和模拟服务API，未卸载本机Demo或操作真实Windows服务。
- 10份PowerShell、13份Portal JavaScript、15份Python、4份Bash脚本的语法检查通过；Compose YAML解析通过，Git空白检查通过。
- 总数：模块661 + 页面/接口/链路/故障210 + 升级卸载35 = **906项通过**。

## 未覆盖的实机范围

- 本机没有已安装的WSL/Linux发行版，Linux卸载脚本的24项root/Linux检查被明确跳过，不计入通过数。Bash语法由Git Bash检查，不能替代Linux安装/卸载验收。
- 没有真实SQL Server域环境，SQL Server采集、AG切换、备份作业执行及gMSA权限仍只有对应合成回归，未完成数据库实机验收。
- Windows服务安装/升级/回退、Ubuntu/Docker实际部署、MySQL其他版本/云服务、多通道规模及生产压力测试未执行。本轮没有运行真实外部邮件/短信网关或制作正式安装包。

## 本地证据位置

忽略目录`.local/full-validation-20261203/`包含：dotnet-results.json、browser-results.json、tool-builds.json、deployment.json、summary.json、每套程序日志、部署日志、真实故障JSON、部署前后状态核对及备份。备份和原始运行记录可能含敏感信息，仅留本机，不随源码ZIP或Git提交。

截图位于`.local/mysql-demo/`，包括live-thread-stopped.png、live-lag-active.png、live-lag-homepage.png及modules-account-desktop.png。原始结果与新文档一起可用于复核；本轮没有将以前通过的检查重复计入906项。
