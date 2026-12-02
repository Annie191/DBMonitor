# MySQL Demo 开发验证记录

日期：2026-12-01（Asia/Shanghai）。状态：本地开发验收，不是正式发行或客户现场验收。

## 1. 实际环境

- Windows x64，源码目录F:/DBMonitor，本地分支demo/mysql-adapter。
- .NET SDK 10.0.402，独立安装在忽略目录.local/dotnet；下载后与微软发行元数据的SHA-512核对。
- Oracle MySQL Community Server 8.4.7 Windows便携发行，两个独立数据目录，监听127.0.0.1:23306/23307。
- MySQL发行ZIP的本次下载SHA-256为FD9BDBD4B5A878D31C8E4067078BD60665B1B3C4677FA1F099416D194B458AFF。此值记录本次下载内容，不替代发布者签名验证。
- 自建隔离测试CA及localhost证书；MySQL、Receiver和Portal均使用TLS；MySQL使用VerifyFull并验证CA与主机名。
- GTID经典复制，独立监控账号；Windows控制台Agent后台运行，未安装Windows系统服务。
- Portal https://localhost:8443，Receiver https://localhost:10081；浏览器为无头Edge/Playwright。

## 2. 构建和依赖

Agent、Receiver、Portal、MySqlDemo工具的Release构建均通过，零警告、零错误。

首次还原发现旧依赖的NuGet审计错误，未禁用审计或降低警告等级：MySqlConnector最终锁定2.6.2；Pkcs显式约束10.0.13；Windows Forms签发工具使用框架自带Pkcs，避免显式引用裁剪警告。最终构建和相关签发回归通过。

## 3. 自动回归

| 检查项目 | 通过数 |
|---|---:|
| AccessChecks | 25 |
| AgentChecks | 23 |
| AlertChecks | 40 |
| BackupChecks | 71 |
| CapacityChecks | 15 |
| CollectorDeletionChecks | 29 |
| ContextChecks | 13 |
| DiagnosisChecks | 30 |
| EnrollmentChecks | 40 |
| FleetChecks | 22 |
| HistoryChecks | 35 |
| LayeredChecks | 50 |
| LicenseChecks | 37 |
| LicenseIssuerChecks | 12 |
| MailChecks | 50 |
| OverviewChecks | 12 |
| MySqlChecks（新增） | 34 |
| 合计 | **538** |

结果来自实际程序输出的PASS条目，每个项目退出码均为0；不是从测试代码推测。机器可读汇总位于.local/regression-results.json，各项目输出保存在.local/*-result.txt。

新增检查覆盖旧JSON缺省SQL Server、引用路径校验、TLS不可关闭、禁止伪装Listener、版本范围、统一快照、取消与连接失败、QPS计算、首样本/重启/计数重置/UUID/来源切换/缺口、空复制、线程停止、NULL延迟、权限缺失、旧Agent能力过滤、引擎身份保持、字段及目标权限、告警独立采样恢复与历史趋势。

原有SQL Server检查使用合成数据或模拟查询会话；验证了代码回归，没有连接真实SQL Server、执行真实AG切换或验证Windows域身份。

## 4. 真实链路检查

MySqlDemo check-live实际完成以下10项：

1. 主实例通过TLS成功执行五组采集查询。
2. 副本通过TLS成功执行五组采集查询，复制正常。
3. 未声明MySQL能力的旧Agent请求不取得MySQL目标。
4. AgentRunner生成批次、HTTPS上报，并收到匹配的持久化ACK。
5. 两个MySQL目标进入选定来源存储，采样载荷没有监控密码。
6. 相同批次重传返回Duplicate ACK。
7. 将已绑定MySQL目标伪造为SQL Server上报得到403。
8. 本机缺失凭据引用时连接失败关闭。
9. 实际错误MySQL密码得到数值认证错误1045。
10. 实际不可信CA导致TLS连接被拒绝。

输出保存在.local/mysql-demo/live-validation.txt。另核对assignment、源码、日志与输出边界，未将实验密码、Token或私钥放入Git跟踪候选文件。

## 5. 真实浏览器和故障恢复

首轮浏览器14项通过，包括Portal创建MySQL对象；后续复测复用既有停用探针，省略重复创建，其他检查继续执行。最终运行结果与截图在.local/mysql-demo/browser-validation.json及同目录PNG。

- 真实登录和MySQL快照、实例版本、线程与GTID显示。
- 快照不包含监控密码；表单只接收CredentialRef。
- 新增MySQL时默认3306和information_schema；通过真实表单保存目标，测试结束后停用该探针并保留历史。
- 历史接口产生实际QPS点，页面未将其标成SQL Server批处理速率。
- 桌面1440px与手机390px检查，手机页面无整页横向溢出，无JavaScript异常。
- 在固定隔离副本localhost:23307实际执行STOP REPLICA SQL_THREAD，I/O线程仍运行；既有后台告警链路生成持久复制告警。
- 执行START REPLICA SQL_THREAD后，告警经独立健康采样恢复；未人工修改告警数据库或伪造恢复记录。
- 通知通道保持停用，未发送真实外部邮件或短信。

保存的截图：performance-desktop.png、replication-mobile.png、replication-alert.png。

## 6. 安装脚本与静态检查

- PowerShell启动、停止脚本通过语法解析；实际完成一次停止并保留全部状态，再启动并继续采集。
- JavaScript语法、Python语法、Bash脚本语法及Compose YAML解析通过。
- Git diff空白检查通过。运行目录、DPAPI文件、数据库、私钥被.gitignore排除。
- 修改与新文件与本次实验密码/Token做字符串比对，未发现运行秘密混入源码。

## 7. 未验证和未交付

- Docker未安装，Compose仅做配置解析与脚本语法检查，未运行容器；实际数据库验证使用Windows便携主从。
- Ubuntu上的构建、安装、升级和资源压力未实机验证。
- Windows服务安装、gMSA/普通域服务账户的真实权限及SQL Server端到端采集未验证。
- MySQL 8.0其他小版本、云数据库及多通道规模未实机验收；当前按实例聚合复制告警。
- 没有自动故障转移、MySQL慢SQL/日志/备份/巡检或完整V3功能验收。
- 没有生成正式发行包、变更冻结软件版本、推送修改到公开GitHub或创建Release。

现场部署前仍须完成相应支持矩阵、兼容、服务身份、备份恢复和回退验收。开发Demo测试不能替代客户生产验证。

## 8. 2026-12-02：复制线程与延迟规则独立判定

先增加AlertEngine回归，在修改实现前实际复现失败：SQL线程为No、延迟NULL时，mysql_replication_lag错误返回true。之后移除混合的ReplicationBad判断，拆分ReplicationThreadBad与ReplicationLagBad，并更新引擎和演示工具调用。

| 同一目标的有效采样 | 线程规则Bad | 延迟规则Bad |
|---|---|---|
| I/O=Yes、SQL=No、延迟NULL | true | null（UNKNOWN） |
| 两线程Yes、无复制错误、延迟61秒，阈值60秒 | false | true |
| 两线程Yes、延迟NULL | false | null（UNKNOWN） |

新增测试还覆盖：线程停止但保留数值延迟、复制错误、阈值等于60秒、多通道中有效超阈值与未知状态并存、两次线程停止不创建延迟incident，以及UNKNOWN中断延迟触发/恢复连续计数。已有延迟incident在延迟UNKNOWN时保持未恢复；两个独立有效健康样本才恢复。

实际运行MySqlChecks 48项、AlertChecks 40项、FleetChecks 22项、LayeredChecks 50项、HistoryChecks 35项，共195项通过，退出码均为0。Agent、Receiver、Portal与MySqlDemo工具Release构建全部通过；旧ReplicationBad调用已清除。

本次使用隔离输出目录.local/replication-rule-fix-artifacts；汇总为.local/replication-rule-fix-results.json。本次没有重启或部署正在运行的Demo，也没有重新执行真实MySQL故障注入；上述规则及生命周期验证使用合成数据和临时SQLite。前述2026-12-01记录按当时事实保留，不能把其538项计作本次重新执行。

按用户要求将开发修复同步到用户Fork的demo/mysql-adapter分支；未改动批次协议、存储结构、权限或正式发行版本。

## 9. 2026-12-02：同Revision的Agent配置更新

先增加真实AgentRunner流程回归：预写含SQL Server和MySQL的assignment.json，模拟Receiver返回同Revision、仅含SQL Server的配置。修复前实际失败于“same-revision capability filtering replaces cached MySQL targets”。

配置同步改为比较Revision、Enabled、IntervalSeconds、License、SamplingVersion、DatabaseLogVersion及Targets.SequenceEqual。SqlTarget为record，按全部属性值比较；缓存仍先写.tmp，再原子替换，成功后更新内存配置。

新增9项检查，验证同Revision的MySQL过滤会更新缓存、停止MySQL采集且上传批次不再包含该目标；反向能力扩展会加入MySQL；停用、周期、凭据引用及端点变更都会生效；值相同但对象实例不同的目标列表不会重复写缓存。测试使用模拟HTTP配置响应、持久化ACK和记录式采集器，不访问真实数据库。

本次实际运行AgentChecks 32项、DiagnosisChecks 30项、MySqlChecks 48项、LayeredChecks 50项、FleetChecks 22项、LicenseChecks 37项，共219项，退出码均为0。Agent与MySqlDemo工具Release构建通过。隔离输出为.local/assignment-cache-fix-artifacts，汇总为.local/assignment-cache-fix-results.json。

本次没有部署或重启运行中的Demo，不会改变既有旧版Agent二进制的行为；使用修复需更新Agent。无批次协议、数据库结构、认证或正式发行版本变更。按用户要求同步到用户Fork同一开发分支。

## 10. 2026-12-02：MySQL UUID可见范围

核对现有权限设计后，沿用“完整实例”资源边界，保留现有字段投影行为，不增加“所有数据库UUID均隐藏”的新限制：授权目标的identity.server_uuid按monitor.read可读；mysql_replication.Source_UUID及上游地址、GTID仍要求全平台monitor.read。当前实例的SQL诊断权限不扩大跨目标拓扑访问范围。

使用合成UUID和已有只读、DBA、监控管理员角色，直接调用/api/snapshot使用的AccessProjection.Snapshot，新增8项服务端投影检查：

- 仅有单实例监控权限、没有SQL诊断权限的只读用户保留自身server_uuid。
- 受限用户的Source_UUID、Source_Host、Source_Port、Retrieved_Gtid_Set、Executed_Gtid_Set均被移除。
- 未授权实例整体从batch和expectedTargets移除，该实例自身UUID也不可见。
- 按环境授权的只读用户遵守相同边界。
- 受限DBA即使有monitor.context.read也不取得上游UUID或GTID。
- 有全平台monitor.read的用户保留自身及上游UUID，无需SQL诊断权限。
- 没有资源授权时不返回任何目标UUID或目标元数据。
- 投影不修改原始快照，后续有权用户仍可读取原数据。

MySqlChecks由48项增至56项；连同AccessChecks 25项、DiagnosisChecks 30项，共111项通过，退出码均为0；Portal Release构建通过。隔离输出为.local/mysql-uuid-policy-artifacts，汇总为.local/mysql-uuid-policy-results.json。

本次测试覆盖真实服务端投影函数和角色范围计算，没有新建运行环境用户或执行真实HTTP登录验收。变更仅为注释、测试和权限策略文档，未改变运行时字段白名单或部署服务。

## 11. 2026-12-02：Portal双引擎展示与代码可读性

统一全部与MySQL筛选下的采集状态入口，展示SQL Server / MySQL能力与各自认证方式。MySQL卡片按可见配置目标显示“已接入 Demo”或“Demo 可接入”；Oracle显示规划中。五组查询固定列出中文名称、原始键、实际状态、错误号和采集时间，缺失结果显示未知；失败结果保留实际错误，空目标范围不会显示采样可用。移除固定60秒周期和Ubuntu接收时间的旧说明。

接入管理的说明、安装引导及实例列表补充双引擎信息，表单按类型切换认证、权限、地址、端口与初始数据库说明；MySQL不再出现域认证或master连接提示。复制表格按通道区分线程状态与延迟观测，停止/错误/过期数据不展示保留的数值延迟。告警规则页增加两条复制规则的独立说明，并开放延迟规则的秒数阈值输入。MySqlCollector、MySqlMetrics整理缩进、代码块和长语句，未改变采集SQL或判断逻辑。

本次实际验证：

| 验证 | 结果 |
|---|---|
| MySqlChecks / AgentChecks / AlertChecks / LayeredChecks | 56 / 32 / 40 / 50项，共178项通过，退出码0 |
| 新增check_mysql_portal_polish.py | Edge浏览器34项通过，退出码0 |
| MySqlDemo check-live | 10项通过，退出码0；包含两个实例各五组TLS采集、AgentRunner至Receiver持久化ACK、能力协商及认证/TLS失败检查 |
| Agent / Receiver / Portal / MySqlDemo Release构建 | 四个项目均成功，零警告、零错误 |
| 四个修改的JavaScript文件 | node --check通过 |

浏览器检查实际登录本地Demo，验证全部/MySQL两种筛选、SQL Server/MySQL表单切换、草稿字段保留、五组真实查询状态、规则控件及390像素手机宽度；没有JavaScript页面错误或页面整体横向溢出。线程停止+NULL延迟、保留61秒数值、健康线程+61秒、健康线程+NULL、无效延迟、复制错误、过期、查询权限不足/缺失及空目标使用浏览器内存中的合成快照，不保存到服务端。截图保存在.local/mysql-demo/polish-*.png，实际查看桌面采集页、桌面MySQL表单及手机复制页。

本次重启本机Demo的Agent、Receiver、Portal并部署当前开发代码，保留原身份、许可、配置、凭据和数据库；两套MySQL进程与数据未重建。C#回归使用.local/portal-polish-artifacts隔离输出，汇总在.local/portal-polish-results.json。本次没有执行真实复制故障注入，也没有验证SQL Server域环境、Windows服务身份或正式安装包；旧故障演示记录不计作本次重新执行。无正式发行版本变化，代码同步用户Fork同一开发分支。

## 12. 2026-12-02：Agent数据库引擎能力与绑定校验

新增collector_engines表记录已认证Agent最近声明的已知引擎与接收时间，在Receiver的配置、心跳、登记和状态查询入口更新。无请求头按SQL Server处理；未上报不虚构MySQL能力，版本号不参与能力推断。能力遥测不修改配置Revision；删除代理移除记录，失效且未注册的登记能力随登记清理。配置下发按当前请求声明过滤。

Portal的管理API提供capabilities，Agent列表、选择卡片及审批详情展示SQL Server/MySQL支持情况与最近声明时间。MySQL不兼容选项不可新选，切换类型保留的不兼容勾选会阻止启用保存；已有绑定可取消，目标可停用。服务端SaveTarget及ApproveEnrollment在配置事务中检查MySQL能力，首选/备用来源均不能绕过。未上报Agent仍可新增SQL Server配置，不要求旧Agent发送新字段或升级。

本次实际运行：

| 检查 | 结果 |
|---|---|
| EngineCapabilityChecks | 新增32项通过：持久化/重开、旧Agent、缺失声明、大小写/去重/未知名、降级、启停、备用来源、审批事务、删除及初始停用目标 |
| MySql / Agent / Enrollment / Fleet / CollectorDeletion / License / Access | 56 / 32 / 40 / 22 / 29 / 37 / 25项，合计241项通过 |
| check_agent_engines.py | 真实HTTP接口及浏览器28项通过 |
| check_mysql_portal_polish.py | 既有Portal34项回归通过 |
| Agent / Receiver / Portal / MySqlDemo Release构建 | 四个项目零警告、零错误 |
| management.js / Start-MySqlDemo.ps1 | JavaScript及PowerShell语法检查通过 |

上述C#合计273项，连同两组浏览器/API合计335项，退出码均为0。真实接口检查创建一个停用、未绑定的临时Agent，验证无请求头、双引擎、心跳及回退写入，未认证声明不更新记录，MySQL无能力保存返回400且不改变配置；finally删除临时Agent并确认能力移除。其余额外代理和待审批对象仅注入浏览器内存响应，没有保存目标或改写真实Agent能力。截图位于.local/mysql-demo/agent-engines-*.png，已查看桌面列表和选择表单；手机宽度无页面整体横向溢出。

本次重启本机Demo应用、自动增建能力表并保留旧配置/身份/许可/凭据/历史；MySQL数据库进程和数据未重建，最终I/O与SQL线程均Yes、延迟0秒、错误号0。首次Demo准备改为先保存停用目标，待真实Agent声明后启用；本次用合成控制库覆盖该规则并解析启动脚本，没有重新初始化整套MySQL环境。C#隔离输出与汇总位于.local/engine-capability-artifacts及.local/engine-capability-results.json。本次没有再次执行复制故障注入、真实SQL Server域环境或Windows服务安装验收；没有正式版本发布。

## 13. 2026-12-02：复制告警详情使用有效延迟

先增加AlertEngine回归并实际复现失败：I/O=Yes、SQL=No、延迟保留61时，详情仍显示61秒。随后新增MySqlMetrics.ObservedLag，只有线程明确正常、无复制错误且延迟为有限非负数时返回读数；ReplicationLagBad与两条复制规则详情均调用该函数。不可用目标/查询不再构造旧数值详情。正常线程的有效61秒仍展示，多通道逐一判断，不把一个异常通道的残留数值套用到另一个通道。

MySqlChecks新增13项，达到69项。新增覆盖SQL/I/O线程停止、复制错误、NULL/负数/NaN/无穷/非数字、有效数值、多通道、目标断连/过期/查询过期，以及AlertStore中incident与firing事件实际落库的详情。线程停止且保留61时，线程规则true、延迟规则null不变，两条详情显示“延迟=未知”。既有触发与恢复连续计数检查继续通过。

本次实际运行MySqlChecks 69项、AlertChecks 40项、FleetChecks 22项、LayeredChecks 50项，共181项全部通过，退出码0；Portal Release隔离构建零警告、零错误。输出位于.local/observed-lag-artifacts，结果汇总.local/observed-lag-results.json，修改前失败记录.local/observed-lag-before.log。

本次使用合成快照和临时SQLite，没有真实复制故障注入或重新执行浏览器验收。尝试更新本地Portal的命令被自动审批拒绝，仅返回“blocked by policy”；命令未执行，运行中的Portal、Agent和Receiver未重启，仍未部署本次修复。源代码按用户授权同步开发分支；历史告警不批量改写，无协议、存储或正式版本变化。

## 14. 2026-12-02：服务端活动告警展示与最新组件真实复制故障验收

本次按用户要求实际停止并保留本地Demo状态，重新构建并启动最新Agent、Receiver、Portal与MySqlDemo工具（四项目Release均零警告、零错误），成功部署前一节未部署的ObservedLag修复及本次前端修改。没有重新初始化数据库、轮换身份或重置许可；测试只在现有演示表提交一次探针增量，保留配置与历史。第13节自动审批拒绝记录描述当时事实，本次已成功更新并实测。

Overview补充按alerts.read范围过滤的activeChecks，返回全部未恢复告警的最小标识/规则/级别/时间字段，不包含SQL、证据或自由文本详情；保留原每目标一条attention摘要。首页与当前检查合并MySQL线程及延迟活动记录，对线程采样问题按目标/规则去重；MySQL范围也提供当前检查和首页关注卡片。前端没有新增延迟阈值判断，恢复由服务端决定。MySQL告警跳转保持引擎，未知/旧版Server/读取失败有明确覆盖说明。

真实执行check_mysql_replication_live.py，20项全部通过，时间为2026-12-02 15:38:46至15:42:16（Asia/Shanghai）：

| 场景 | 真实采样与结果 |
|---|---|
| 正常基线 | I/O=Yes、SQL=Yes、延迟0秒；两条复制规则均无活动告警 |
| STOP REPLICA SQL_THREAD | 15:38:57与15:39:12两个不同采样中SQL=No、延迟NULL；线程incident触发且详情“延迟=未知”，没有创建延迟incident；前端线程记录不重复 |
| START REPLICA SQL_THREAD后线程恢复 | 15:39:27.050162第一个健康采样GoodCount=1，incident仍活动；15:39:42.0651554第二个独立健康采样才产生resolved事件 |
| 真实延迟 | 短时锁住副本dbmonitor_demo.probe并在主库提交一次探针更新；两线程保持Yes，15:40:57延迟67秒、15:41:12延迟82秒，超过现有60秒阈值的连续两个采样触发延迟incident，未触发线程告警 |
| 前端活动记录 | 当前检查和MySQL首页实际显示服务端延迟incident；截图同时记录82秒有效读数，无浏览器阈值复算 |
| 已有延迟告警遇到UNKNOWN | 释放表锁后再次停止SQL线程，15:41:27与15:41:42两个NULL延迟采样将GoodCount/BadCount归零，原延迟incident保持活动，没有误恢复 |
| 延迟告警恢复 | 再次启动SQL线程；15:41:57.0942574第一个健康采样仍活动，15:42:12.1039792第二个不同采样才恢复。两条规则最终均无活动告警，线程Yes/Yes、延迟0、错误号0 |

真实测试从运行中的Portal读取快照/API，并以只读SQLite核对conditions.LastSample、GoodCount与incident状态，不构造采样或直接写入告警数据库。真实输出.local/mysql-demo/replication-live-validation.json保存逐次观测、两次恢复的原始时间戳、规则配置及实际Agent/Receiver/Portal二进制SHA256。截图live-thread-stopped.png、live-lag-active.png、live-lag-homepage.png保存在同一忽略目录；已查看延迟活动页和首页截图。专用表锁已释放，SQL线程已恢复，没有修改阈值或外发通知配置。

补充验证：OverviewChecks 17项、MySqlChecks 69项、AlertChecks 40项、AccessChecks 25项、FleetChecks 22项，共173项通过；浏览器活动清单夹具11项、既有Portal回归34项通过。连同真实MySQL故障20项，本次共238项，退出码均为0。三份修改的JavaScript语法检查通过。C#隔离输出.local/live-replication-artifacts，结果汇总.local/live-replication-results.json。夹具结果与真实故障结果分别记录，不将历史检查重复计入本次。验证范围仍为本地Windows控制台Agent/MySQL 8.4.7，不包含SQL Server域环境、Ubuntu实机或正式Windows服务安装验收；无正式版本发布。

## 15. 2026-12-03：真正SQL Server-only旧Runner的缓存回退兼容

实际复现：使用初始源码提交6bbf68eda902e23094ff0dfc8195dc612d1630a4中未经修改的AgentRunner.cs及Models.cs编译独立测试进程。混合缓存包含SQL Server和MySQL，Receiver响应仅SQL Server但Revision不变时，旧Runner确实忽略Targets差异，分发并上传了mysql目标ID。该进程未引用当前Agent/Contracts程序集；baseline.json记录两个冻结源文件和六个未改变链接依赖的SHA256，测试逐一校验。SQL采集器和HTTP响应是夹具，缓存读取、旧比较、分发、Spool及ACK路径均运行原始旧Runner；不把当前Runner缺少Header的模拟计作本项证据。

随后新增服务端回退正例，修改前实际失败于“SQL-only rollback advances server revision exactly once”。修复RecordEngineCapabilities：在同一SQLite事务中比较已知引擎集合，已注册Agent首次确认能力或集合真正变化时，递增一次全局Revision并写collector_engines_changed审计。顺序、大小写、重复项和忽略的未知引擎不造成重复递增，日常相同声明只更新时间；待审批身份不递增全局Revision。首次确认也递增，覆盖缓存来自MySQL版本但Server尚无能力记录的迁移。许可过期仍允许该缓存失效元数据更新，采集许可保持暂停。

正例复用负例的同一数据目录：旧Runner收到新Revision后替换assignment.json，只分发/上传SQL Server目标，数据库日志目标列表不再包含mysql，过时MySQL Spool被旧Runner原有过滤逻辑移除；身份及本机凭据引用标记保持不变。测试同时确认License、SamplingVersion和DatabaseLogVersion未变化，成功更新确实依赖Revision。另验证无前次能力记录的迁移、8个并发等价回退请求只递增一次且仅一条审计；其他Agent仅收到一次Revision变化，目标内容不变。保留新版Targets值比较作为额外防线。

刷新成本：一次真实能力变化使其他Agent在下一次配置拉取时也读取新Revision并可能重写相同缓存，不更改其目标/凭据/周期。当前上限100个Agent、正常拉取间隔60秒；首次Server升级且记录为空时，每个已注册Agent首次确认各递增一次，管理表单可能需刷新重试。没有将该协议分析或并发回归描述为百Agent性能压测。

实际验证结果：LegacyRollbackChecks 28项（包含冻结源码/依赖完整性及原始旧Runner流程）、EngineCapabilityChecks 35项、AgentChecks 32项、MySqlChecks 69项、EnrollmentChecks 40项、FleetChecks 22项、CollectorDeletionChecks 29项、LicenseChecks 39项、AccessChecks 25项、DiagnosisChecks 30项，共349项通过，退出码均为0。Receiver和Portal隔离Release构建零警告、零错误；Agent及两个回归程序随测试编译通过。输出与汇总分别为.local/legacy-rollback-artifacts和.local/legacy-rollback-results.json，修复前失败日志.local/legacy-rollback-before.log。

边界：此修复要求旧Runner首次成功获取更新后的Receiver配置。独立离线负例确认旧二进制在Receiver不可达时仍会沿用旧混合缓存；服务器无法改变其本地离线行为。离线回退前必须先停Agent、备份数据目录，仅备份移走DataDirectory/assignment.json；不要清空身份、凭据、许可或Spool。未验证历史发行安装介质、真正SQL连接、Windows服务回退或客户现场环境。本次没有重启/部署运行中的本机Demo、执行复制故障注入或重新导出上一轮审查包；原审查包仍对应其清单中的d21462b。无协议字段、存储结构或正式版本变化，代码同步用户Fork的demo/mysql-adapter开发分支。

## 16. 2026-12-03：审批校验最终全部MySQL绑定来源

先在EngineCapabilityChecks增加回归，修复前实际失败于“approval validates existing downgraded MySQL collectors as well as new Agent”：已有modern来源回退为仅SQL Server，新pending-new来源明确支持MySQL，同时选择SQL和MySQL两个目标，旧审批路径仍可接受不合法的最终MySQL绑定。

修复ApproveEnrollment，先构造包含全部原有来源与新来源的updatedTargets，对所选目标的完整Collectors校验后，将同一目标列表交给配置保存。保留既有启停状态、首选来源及原事务边界；能力检查仍覆盖被选择的停用目标，审批不会自动启用它。新增5项检查，覆盖已有来源不支持/缺失能力记录的拒绝、多目标配置及Revision不变、新设备保持pending且不能通过采集认证、无成功审批审计。已有来源恢复MySQL能力后，审批能够正常成功。

本次实际运行EngineCapabilityChecks 40项、EnrollmentChecks 40项、FleetChecks 22项、LicenseChecks 39项、LegacyRollbackChecks 28项，共169项通过，退出码均为0；Portal隔离Release构建零警告、零错误。输出.local/approval-bindings-artifacts，结果汇总.local/approval-bindings-results.json，修复前失败日志.local/approval-bindings-before.log。测试使用合成控制库及原有旧Runner回归，不访问真实数据库或新增实际运行环境账号。

本次没有部署或重启本机Demo，也没有重新执行浏览器、MySQL故障或正式安装包验收；更新Portal及其Infrastructure程序集后生效。未修改Agent/Receiver协议、数据库结构、权限定义、既有历史或正式版本，代码同步用户Fork的demo/mysql-adapter分支。

## 17. 2026-12-03：复制UNKNOWN进入明确的观测问题列表

核对后确认，原代码的通用health分支已能把部分NULL延迟分类为unknown并加入列表，但使用“复制延迟未知”等通用条目与采集链路说明，不具备统一的观测问题类别；缺少复制查询且其他查询成功时，还可能被分类为正常。新增浏览器回归在修复前实际失败于“all NULL delay appears as incomplete observation”，没有把原有部分UNKNOWN已经进入列表的行为误写为完全缺失。

MySqlUI新增currentIssue统一三态映射：BAD沿用mysql_replication线程故障问题，UNKNOWN生成独立的mysql_replication_observation检查项和“复制观测不完整”说明，OK不进入问题列表。portal.js使用该映射；缺失/不可用复制查询不再因queryOk前置条件而被跳过。UNKNOWN条目没有告警规则ID或incident身份，不新增写请求；已有未恢复告警继续单独展示。断连、过期及链路失败保持原分类。灰色标记和顶部说明明确区分未知、故障和时效问题。

新增check_mysql_unknown_checks.py，21项通过：全部/MySQL范围的首页与当前检查、NULL延迟、缺失线程/复制查询、权限失败查询、BAD/UNKNOWN优先级、健康及独立实例、过期、已有延迟告警并存、灰色样式、手机宽度、无写请求和无JavaScript错误。截图mysql-unknown-current-desktop.png和mysql-unknown-current-mobile.png保存在.local/mysql-demo，已实际查看。延迟NULL与并存告警均为浏览器内存夹具，不是本轮真实数据库故障。

check_mysql_active_checks.py 11项、check_mysql_portal_polish.py 34项回归通过；两份脚本改为在测试浏览器中加载工作区portal.js/mysql-ui.js，不依赖运行Demo是否已部署这些静态文件。MySqlChecks 69项与AlertChecks 40项通过，包含线程健康+NULL延迟保持线程规则false、延迟规则null，以及UNKNOWN不会触发或恢复延迟incident的后端回归。本次共175项，退出码均为0；两个修改JavaScript语法检查通过。

本次未部署/重启Demo、修改服务端告警逻辑或规则、执行真实复制故障。更新Portal静态资源后生效。C#隔离输出.local/mysql-unknown-artifacts，结果.local/mysql-unknown-results.json；浏览器日志.local/mysql-unknown-check_*.log及修复前记录.local/mysql-unknown-before.log。未改变协议、存储、权限或正式发行版本；代码同步用户Fork的demo/mysql-adapter分支。

## 18. 2026-12-03：首页与当前检查共用告警覆盖状态

先补充“meta.attention存在但meta.activeChecks缺失”的首页回归，修改前实际失败于“homepage detects attention without complete activeChecks”。原checkNotice已提示缺少完整清单，而renderCard仍使用独立的旧判断，并可能在代表摘要为空时确认“没有未恢复告警”。

新增私有coverageStatus，checkNotice和renderCard共用其提示、警告样式和完整性结果。权限、读取失败、加载中、缺少活动清单、缺少摘要、检测/摘要过期和完整状态由一处判断；模型在摘要非数组时安全降级。旧Server已有代表告警保留展示，但明确无法确认完整覆盖；完整性不足或读取异常时，不显示“当前可见对象没有未恢复告警”的确认。活动清单与摘要完整、及时且均为空时，原确认仍可正常出现。

check_mysql_active_checks.py由11项增至20项，新增首页缺少activeChecks、两页提示一致、无错误空告警确认、警告样式、旧代表记录保留、异常摘要类型、过期、完整空清单及读取失败检查。连同UNKNOWN浏览器21项与Portal浏览器34项，共75项全部通过，退出码0；attention-ui.js语法检查通过。三份浏览器脚本均加载工作区portal.js/mysql-ui.js/attention-ui.js，覆盖本轮源代码，未依赖运行Demo的旧静态文件。日志.local/alert-coverage-check_*.log，修复前记录.local/alert-coverage-before.log。

本次是浏览器响应夹具回归，没有启动真正的旧版Server、修改服务端数据、部署/重启Demo或执行MySQL故障；更新Portal静态资源后生效。未修改告警规则、服务端协议、存储或正式发行版本，代码同步用户Fork的demo/mysql-adapter分支。

## 19. 2026-12-03：activeChecks限定MySQL复制规则

先调整OverviewChecks混合告警夹具，修复前实际失败于“active checks exclude unrelated SQL Server and MySQL rules”。原查询未按规则过滤，会把大量无关活动记录传输给只消费两条复制规则的前端。

将activeChecks独立查询改为显式rule_id IN ('mysql_replication','mysql_replication_lag')，同时保留resolved_at IS NULL、原目标权限过滤、排序及最小返回字段。没有增加分页、数量上限或最近一个月截断，全部未恢复的匹配复制告警继续返回。原attention、counts、targets及告警中心Search查询未收窄；其他数据库/规则的摘要和告警历史继续按原范围工作。

OverviewChecks由17项增至19项，混入大量无关SQL Server记录、同一MySQL目标的query告警与已恢复延迟记录，验证只返回两条复制规则；保留73条未恢复MySQL复制记录，包含45天前记录和第70个批量目标，证明没有50行/近期截断。目标范围及空权限范围仍有效，通用摘要保留其他规则，同一MySQL目标的总活动计数仍含query告警。

本次实际运行OverviewChecks 19项、MySqlChecks 69项、AlertChecks 40项、AccessChecks 25项，共153项通过，退出码0；Portal隔离Release构建零警告、零错误。输出.local/active-checks-scope-artifacts，结果.local/active-checks-scope-results.json，修改前记录.local/active-checks-scope-before.log。

本次使用合成告警和临时SQLite，没有部署/重启本机Demo或重新执行浏览器、真实MySQL故障及性能压测；更新Portal后生效。保持返回字段形状、权限边界、存储结构与正式版本，明确activeChecks内容收敛为MySQL复制规则；代码同步用户Fork的demo/mysql-adapter分支。

## 20. 2026-12-03：已有实例锁定引擎及MySQL版本范围

先增加编辑已有SQL Server实例的浏览器回归，修复前实际失败于“existing SQL Server engine chooser is disabled”。Portal现在禁用已有实例的数据库类型选择，并提示更换类型需创建新监控标识；新增实例仍可切换SQL Server/MySQL并采用对应默认端口和初始数据库。

禁用控件不会进入FormData，因此readTarget从已有配置保留原类型，再据此处理凭据引用和TLS字段。回归检查提交载荷中SQL Server的Listener类型、自定义端口/数据库及证书选项，以及MySQL的类型、凭据引用和自定义连接参数；同时覆盖强制派发类型变更事件时不重置原连接，以及跳转Agent登记再取消返回时保留MySQL编辑草稿。服务端禁止原监控标识更换引擎的校验保持不变。

数据库类型选项、MySQL表单提示、采集器卡片及Demo文档统一标注“MySQL 8.x（8.0.22+，主要验证 8.4）”；表单与文档明确MySQL 9.x和MariaDB不在支持范围。版本判定代码未扩展，新增8.0.22接受、8.0.21拒绝及9.x拒绝的边界回归。既有真实数据库验证仍为Windows MySQL Community 8.4.7，本轮没有实际运行其他MySQL版本。

本次实际运行check_target_engine_form.py 16项、check_mysql_portal_polish.py 34项、MySqlChecks 71项，共121项通过，退出码均为0；management.js与portal.js的Node语法检查通过。两份浏览器脚本均加载工作区JavaScript；新表单测试使用合成目标及代理，并拦截保存请求返回合成配置，没有向运行环境保存实例。已查看.local/mysql-demo/locked-mysql-engine-form.png，确认禁用类型、原连接参数及两项提示显示正常。

修复前记录.local/target-engine-before.log，浏览器日志.local/target-engine-check_target_engine_form.py.log和.local/target-engine-check_mysql_portal_polish.py.log，C#日志.local/target-engine-MySql.log，隔离编译输出.local/target-engine-artifacts。本轮未部署或重启本机Demo、执行真实复制故障或制作正式安装包；更新Portal静态资源后生效。未改变数据库支持实现、协议、存储结构及正式版本，代码同步用户Fork的demo/mysql-adapter分支。

## 21. 2026-12-03：最新部署后的全模块回归及真实故障重测

按用户要求整体部署产品代码4dd5252后，重新运行19套模块回归661项、Windows升级/卸载隔离35项、真实链路10项、浏览器及真实故障200项，共906项全部通过，退出码0；另有24项Linux专用卸载检查因本机没有可用Linux发行版而跳过，不计通过。新增check_portal_modules_live.py直接检查部署后的各模块页面、20个读取API、账号许可及登录退出，48项通过。

实际停止/恢复SQL线程、制造68秒及83秒延迟，确认线程与延迟告警独立、UNKNOWN不恢复活动延迟事件，并对线程/延迟分别验证第一次健康采样保留、第二次独立健康采样恢复。当前I/O和SQL均Yes、延迟0、复制错误号0，两条告警已恢复；锁助手已退出。

Agent、Receiver、Portal、Demo重新构建并启动；实际提供的24个Portal静态文件与源码一致，部署DLL哈希与故障记录一致。配置、身份、凭据、许可安装密钥、目标绑定及历史保留。全部工具构建、各语言脚本语法检查通过。真实SQL Server域环境、Windows服务和Linux/Docker实机范围仍未验收，没有正式版本发布。

完整模块数量、实机时间戳、合成与真实数据范围及证据路径见[本轮全模块验证报告](full-validation-2026-12-03.md)。本轮日志和备份保存在.local/full-validation-20261203；不再将前述各节“未部署”的历史状态误认为当前状态。

## 22. 2026-12-03：接收侧能力过滤与SQL Server事件边界

补齐托管Receiver接收Batch时的已保存引擎能力校验及数据库事件的SQL Server专属边界，修复提交8c07f69已整体部署。新增41项独立HTTP回归，让真正旧Runner直接访问真实Receiver更新混合缓存、仅上传SQL Server并取得持久化ACK；其余数据库查询使用夹具。已有能力变化递增Revision、审批完整绑定及首页覆盖提示修复重新验证通过。

20套模块702项、8组浏览器/真实故障200项、真实链路10项，共912项最终通过，0项失败；没有将前一轮升级卸载35项重复计入。实际再次停止/恢复SQL线程、制造66秒和81秒延迟，验证UNKNOWN保持及两次独立健康采样恢复；最终线程Yes/Yes、延迟0、错误号0、两条告警恢复，配置/身份/凭据/历史保留。

首次实链路测试遇到原check-live与后台Agent共用队列锁，已将一次性探针缓存/Spool隔离并重跑通过，未修改后台Agent队列锁逻辑。构建零警告、零错误；详细复现、ACK过滤语义、部署证据及未验收边界见[Receiver修复验证报告](receiver-ingestion-validation.md)，日志与备份在.local/receiver-boundary-fix。无协议字段、存储结构或正式版本变化。

## 23. 2026-12-03：混合Spool、零目标重放及回退准备

实际复现冻结旧Runner在本地删除混合历史、零目标不重放，确认仅靠Receiver能力过滤不足以保护旧Spool。当前Agent不再按Assignment缺少目标整批删除，并在启用但零目标时重放；新增先确认SQL Server新配置、只排空历史的回退准备入口。真实Agent命令行经证书固定HTTPS交付原BatchId并保存SQL查询内容后，再启动冻结旧Runner成功；未经准备的旧二进制仍保留原有限制。

21套模块733项、8组浏览器/实机200项、真实链路10项，共943项最终通过，0项失败。其中Agent 43、Receiver 54、Demo清理7、旧Runner 28；ReceiverChecks在Nullable/TreatWarningsAsErrors与额外--warnaserror下Release零警告、零错误。databaseType已进入诊断白名单并验证最终落库；成功探针即时清理，失败现场保留7天并跳过活动/无标记/链接目录，真实成功探针未留下新目录。

修复提交31cc616整体部署并完成真实SQL线程停止、66/81秒延迟、UNKNOWN保持及两次健康采样恢复，最终线程Yes/Yes、延迟0、错误号0，告警恢复，配置/身份/凭据/历史保留。完整命令、旧二进制前置条件、实机时间戳及证据路径见[Spool衔接验证](spool-handoff-validation.md)。本轮日志及备份在.local/spool-handoff-fix，无正式版本发布。
