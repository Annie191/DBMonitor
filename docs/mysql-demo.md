# MySQL Monitoring Adapter Demo

状态：开发Demo，最初完成于2026-12-01，2026-12-03补充旧Agent回退兼容，尚未正式发行。产品所有权声明及原有冻结交付保持不变。按用户要求，代码同步到用户Fork的 `demo/mysql-adapter` 分支。

本任务以用户提供的面试 Demo 说明为依据，使用 **Windows Agent**，优先完成基础接入与经典复制。仓库早期总体设计中的 Linux Worker、PostgreSQL、React 重构不属于本次范围。

## 1. 数据流和兼容方式

```mermaid
flowchart LR
  UI[Portal: 类型、地址、CredentialRef] --> Control[既有托管配置]
  Control -->|Agent 主动拉取| Runner[AgentRunner]
  Secrets[Agent 本机 DPAPI 凭据] --> MySQL[MySqlCollector / VerifyFull TLS]
  Runner --> Dispatch[IDatabaseCollector 分发]
  Dispatch --> SQL[原 SqlCollector / Windows 域认证]
  Dispatch --> MySQL
  MySQL --> Batch[QueryResult / TargetSnapshot / SampleBatch]
  SQL --> Batch
  Batch --> Spool[既有有界 Spool]
  Spool -->|HTTPS POST /api/v1/batches| Receiver[Receiver: 身份、绑定、端点、引擎校验]
  Receiver -->|事务提交后 ACK| Spool
  Receiver --> Selected[SQLite / 选定数据来源]
  Selected --> View[Portal: 权限投影、趋势、复制告警]
```

历史 `SqlTarget` 类型名称暂时保留，增加 `databaseType`、`credentialRef`；缺省仍为 `sqlserver`。`TargetSnapshot` 增加同样默认值的引擎字段。批次版本仍为 1，路径和 ACK 未重写。

新版 Agent 拉配置时声明 `X-DBMonitor-Engines: sqlserver,mysql`；未声明的旧 Agent 只收到 SQL Server 目标。Receiver 独立校验目标 ID、端点、类型及引擎；MySQL 不能伪装 Listener 绕过实例额度。改变已有对象的引擎必须创建新 ID，以免混用历史。Portal编辑已有实例时禁用数据库类型并提示创建新监控标识；保存及返回编辑草稿时保留原类型、凭据引用和连接参数。新增实例仍可切换数据库类型。

Receiver在已认证的配置请求、心跳及登记/审批状态请求中保存最近一次引擎声明和接收时间。缺少声明按旧版SQL Server能力处理；明确声明仅采用识别的引擎名，不根据版本号猜测MySQL能力。尚未请求过Receiver的Agent显示“尚未确认”，仍可按原流程配置SQL Server；启用MySQL必须先收到明确的mysql声明。能力写入collector_engines表；已注册Agent首次确认能力或已知引擎集合变化时，在同一事务中递增一次全局Revision，并写入collector_engines_changed审计，不修改设备令牌或目标配置。

托管Receiver接收采样批次时，从同一控制库快照读取绑定配置与最近能力声明；没有能力记录时仅按SQL Server处理，批次自带Header不能提升能力。所有目标仍须匹配启用绑定、ID、Kind及端点；对受支持目标还须匹配数据库类型。不支持的已绑定目标被移除后再校验并保存其他目标，因此旧缓存中的MySQL（包括旧采集器误标为SQL Server的MySQL目标）不会落入原始批次、选源或历史，也不会阻塞同批合法SQL Server数据。未绑定、端点错误或受支持目标伪造类型仍整批403，不作为能力回退过滤。

ACK表示本批已处理：原BatchId不变，只确认持久化后的合格子集；能力过滤会产生target_engine_filtered诊断。全部目标均被过滤时保存不含目标数据的空回执并ACK，让旧Spool可清理；不把该空批当成客户端可提交的合法live空批。重试返回Duplicate ACK，后续能力恢复也不重新导入同一BatchId中已丢弃的数据；新能力下的新批次正常接收。空回执不会清除既有SQL Server选源或历史。数据库事件接收另外要求当前sqlserver能力、SQL Server类型且Kind为instance，MySQL和Listener均不得写入SQL Server事件存储。

接收边界的独立HTTP旧Runner回归及整体部署后的912项复测见[Receiver修复验证报告](receiver-ingestion-validation.md)。运行`.local/dotnet/dotnet.exe run --project tests/DBMonitor.ReceiverChecks -c Release`可使用独立控制库/端口复测，不连接真实SQL Server；真实MySQL故障仍使用专用本机脚本。

集合按已知引擎去重并忽略顺序/大小写；等价请求、重复心跳仅更新时间，不递增Revision。未审批登记的能力变动不刷新全局配置，审批本身会递增Revision。首次确认也递增，是为了处理“缓存来自支持MySQL的版本，但Server还没有该Agent能力记录”的迁移情况。能力与Revision同步提交；并发相同声明只使Revision增加一次，许可暂停不阻断这项缓存失效元数据更新，也不会解除许可暂停。

接入管理的Agent列表、实例选择框和审批页展示能力。新选MySQL采集来源时，不支持或未确认的Agent不可选；首选与备用代理都要满足能力要求。切换类型后保留的不兼容勾选会提示并阻止启用保存，服务端在同一配置事务内再次校验；代理审批绑定也不能绕过。能力回退不会自动删除目标、改绑或重写历史，Receiver下次下发会按当前请求声明过滤；已有目标仍可先停用或改用兼容来源。能力与在线状态分别展示，声明支持不代表账户、TLS或连接已经成功。

审批使用最终的“原有代理 + 新代理”目标列表校验，已有来源能力回退或尚未确认时也会拒绝，且不会部分写入其他目标、激活设备令牌或增加Revision。若需用新Agent替换不兼容的旧来源，可先不绑定目标批准新Agent，再在实例配置中替换原来源。审批保留目标原有启停状态。

部署此修复需同步更新Receiver和Portal；现有新版Agent已发送该请求头，无需仅为上报能力再次升级。旧Agent仍能采集SQL Server，只有需要MySQL时才升级。Server更新后能力初始为空，等待Agent下一次配置请求/心跳后刷新接入管理。控制库自动增建能力表，既有配置和历史保留。

新版Agent同步配置仍比较Revision、启停、采样周期、许可、能力版本及目标record值列表；同Revision下其他响应差异也能更新缓存。2026-12-03起，Server还会在能力变化时递增Revision，让只比较Revision等旧字段的SQL Server-only Agent在首次成功拉配置时也替换混合缓存；不要求旧二进制包含Targets比较修复。

全局Revision方案的成本是：每次真实能力变化，其他Agent在各自下一次拉配置时也看到一次新Revision，可能重写等价缓存；其目标、身份、凭据与采样周期保持不变。当前上限100个Agent，正常配置拉取间隔60秒；不会因每次心跳持续广播。首次升级Server、已注册Agent能力记录为空时，每个Agent首次确认各递增一次，因此管理表单可能需要刷新后重新保存。此处评估为协议行为和回归验证，未声称完成百Agent性能压测。

当前Agent不再因过滤后的Assignment缺少某个目标而直接删除整个历史批次；历史原始字节和BatchId交给Receiver裁决，匹配持久化ACK后才删除队列文件。Assignment启用但目标为零时，仍重放既有队列，不采集或制造空live批次。绑定确实删除/端点变更而返回403时保留原文件，便于检查；正常采集的24小时及容量保留策略仍适用。

回退到不含本次修复的旧二进制前，必须先停止Agent并备份完整数据目录。旧Runner确实会删除混合Spool，且零目标时不重放，因此仅更新Revision或移走assignment.json不足以保护历史。应使用含本次修复的新版Agent，在Receiver可达时执行：

```powershell
# Agent保持停止；使用现有配置和原数据目录，不创建新的设备身份。
& '当前新版Agent所在目录\DBMonitor.Agent.exe' --config '现有agent.json的绝对路径' --prepare-sqlserver-rollback
```

此模式声明仅支持SQL Server、确认取得新SQL Server Assignment，只上传既有Spool，不连接数据库或生成新批次，也不按过期/容量清理历史。每次最多10批、5秒上传预算；退出码0表示队列排空且已取得匹配ACK，之后保持Agent停止再替换为旧二进制。退出码2表示仍有队列、Receiver不可达/拒绝、配置不满足或许可暂停，应保留现场解决后重试；退出码1为启动/配置错误。未取得新配置时即使队列为空也不会报告准备成功。

离线时不要将未处理的混合队列交给旧Runner；保留原目录等待Receiver恢复。不要清空身份、凭据、许可或Spool，也不要仅删除Assignment就认为可安全回退。真正旧Runner的原始限制不能靠服务端修改消除。原始失败对照、实际Agent HTTPS准备流程及本轮943项复测详见[Spool衔接验证](spool-handoff-validation.md)。

先更新Server再部署新版Agent。旧Server不会提供MySQL托管任务；不能把手工配置的MySQL采集直接发给旧Server并据接收成功判断兼容。

复用原来最多两目标并发、每目标串行、12 秒总采集预算、3 秒查询超时、5 秒连接超时、15 秒性能轮询、有界缓存和持久化确认。MySQL Demo 每轮执行五组固定只读查询，不使用 SQL Server 的日志/XEL采集任务。

## 2. 已实现与边界

| 能力 | 当前行为 |
|---|---|
| 支持范围 | MySQL 8.x（8.0.22+，主要验证 8.4）。代码仅接受 Oracle MySQL 8.x且最低为8.0.22；真实验证为 Windows MySQL Community 8.4.7。其他8.x版本、Linux部署、云数据库需另行验证；MySQL 9.x和MariaDB不在支持范围 |
| identity | UUID、版本、主机、版本说明 |
| mysql_status | Uptime、连接数、活动线程、Queries/Questions等固定状态项及有限InnoDB基础计数 |
| mysql_variables | max_connections、read_only、super_read_only、gtid_mode |
| mysql_replication | 各通道I/O和SQL线程、延迟、错误号、GTID；不上传复制密码、来源用户名、原始错误正文或文件路径 |
| mysql_databases | 当前账户可见schema、字符集、排序规则；不声称已发现全部业务库或完整容量 |
| 趋势 | QPS=ΔQueries/实际秒数、连接数、活动线程；首样本、重启、UUID/来源变化、计数倒退和10–180秒以外间隔没有速率 |
| 复制告警 | 线程与延迟分别判断。线程停止或错误触发线程告警；仅线程正常、无复制错误且有有效延迟值时判断延迟是否超过默认60秒，连续两次触发；恢复需两次独立健康采样。线程停止或延迟NULL不会被误判为延迟超阈值或健康恢复 |
| 角色 | 展示副本通道和只读状态；采集进程存活期间观察到只读状态/通道数改变时记诊断事件，不推断精确故障转移时间或完整主从关系 |
| 数据质量 | 权限不足、超时、版本不支持、载荷超限和过期独立展示；NULL延迟不填0；独立实例空复制结果不是失败，也不因此断言其是主库 |

本版不交付自动故障转移、GR/InnoDB Cluster、慢SQL原文、完整历史Top SQL、MySQL日志诊断、备份或巡检报告。复制告警目前按实例聚合，多通道异常在同一事件详情展示；不是每通道独立策略。

SQL Server继续使用原SqlCollector和域服务身份。MySQL专属规则不会评估SQL Server，SQL Server专属规则不会评估MySQL。现有SQL Server告警配置、历史和用户数据不重置。

后端延迟规则和复制告警详情统一使用MySqlMetrics.ObservedLag提取有效读数。例如SQL线程No但Seconds_Behind_Source仍为61时，线程规则异常、延迟规则UNKNOWN，两条规则详情都显示“延迟=未知”；线程正常且无复制错误时仍显示有效的“延迟=61 秒”。详情同时遵循目标/查询可用性，断连或过期不会展示残留延迟。已有历史事件按当时观测保留，不批量改写；新详情需运行包含本次修复的Portal。

Portal演示入口：

- 「接入配置 → 接入管理」新增实例时选择数据库类型，表单会切换认证、权限、端口及初始数据库说明；编辑已有实例时类型不可切换，更换类型需创建新监控标识。MySQL选项及采集器卡片明确标注“MySQL 8.x（8.0.22+，主要验证 8.4）”，表单同时提示9.x和MariaDB不在支持范围。SQL Server使用域服务身份；MySQL使用每台Agent本机的凭据引用与TLS，不在Portal填写数据库密码。
- 「采集状态」在全部或MySQL范围均展示双引擎能力卡片。MySQL有配置目标时显示“已接入 Demo”；五组查询分别显示名称、原始查询键、状态、错误号及采集时间，未取得结果的组显示“尚未采集”。卡片表示已配置的接入范围，连接和采集是否成功以下方实际结果为准。
- 「集群与复制」分别展示每个通道的线程状态和延迟观测；线程停止、复制错误、过期或延迟无效时显示未知。数字延迟只是有效读数，是否产生“复制延迟偏高”事件由独立告警规则的阈值和连续次数决定。
- 「告警中心 → 告警规则」中，MySQL复制线程异常使用固定状态判断，复制延迟偏高可编辑秒数阈值。Oracle仍处于规划阶段。

首页“需要关注的实例”和“当前检查结果”合并当前采样与服务端未恢复的MySQL复制告警，包含线程及延迟两条规则，不在浏览器重算阈值。服务端Overview提供按权限过滤的activeChecks完整清单；即使同一目标另有更严重告警，延迟告警也不会被代表记录遮住。第一次健康采样后，未恢复告警仍展示；服务端确认恢复后才移除。告警读取失败/过期或旧Server缺少清单时显示覆盖说明，前端不把读取失败当作恢复。

activeChecks专供MySQL复制逐条检查，仅返回mysql_replication、mysql_replication_lag两条规则的全部未恢复记录，并保留目标权限过滤；不增加分页、数量或最近一个月的截断。其他规则由通用attention摘要、计数和告警中心的分页查询呈现。将来如扩展全引擎逐条列表，需另行设计按目标获取或分页接口。

首页与当前检查共用同一覆盖状态：即使旧Server有attention代表摘要，缺少activeChecks也显示“暂未提供完整活动告警清单，无法确认全部未恢复告警”，并保留已有代表记录。缺少摘要、读取失败或数据过期同样显示不完整/警告提示；只有活动清单和摘要均完整、及时且为空，首页才确认“当前可见对象没有未恢复告警”。

复制观测采用三态：已知线程停止或复制错误为BAD，当前检查显示“复制线程异常”；NULL/无效延迟、缺失线程字段或不可用复制查询为UNKNOWN，首页和当前检查显示“复制观测不完整”及灰色未知标识；有效健康状态和独立实例的空通道结果为OK，不进入问题列表。UNKNOWN是采样观测问题，不绑定新的incident，本身不触发复制线程或延迟告警。若先前已有服务端未恢复告警，它与当前UNKNOWN分别展示，直到服务端根据有效采样确认恢复。断连、目标过期等继续使用原有链路/时效分类。

## 3. 凭据与最小权限

Portal只保存地址、类型和引用名，Assignment与assignment.json均没有数据库密码。每台绑定Agent必须单独配置同名引用。

在管理员64位PowerShell中运行已构建的Agent；密码通过不回显的交互输入，不放在命令行：

```powershell
.\.local\dotnet\dotnet.exe src\DBMonitor.Agent\bin\Release\net10.0\DBMonitor.Agent.dll `
  --store-mysql-credential mysql-production `
  --credential-directory 'C:\ProgramData\DBMonitor\Agent\data\credentials' `
  --credential-service-account 'CONTOSO\gmsaDBMon$' `
  --mysql-ca 'C:\ProgramData\DBMonitor\Agent\mysql-ca.pem'
```

使用DPAPI LocalMachine加密，并收紧目录DACL，只允许SYSTEM、管理员、配置操作者及指定服务账户访问。服务账户仅需读取凭据；它还需读取CA文件。目录不能是重解析点。Windows管理员仍拥有主机级访问能力。首次安装请先完成Agent目录/身份配置，再设置凭据；演示环境使用当前Windows用户运行控制台Agent，没有安装系统服务。

MySQL始终使用VerifyFull，验证证书链和主机名；自签名CA需通过本机凭据配置引用。禁止TrustServerCertificate、明文降级、LOCAL INFILE和公钥自动获取。密码轮换后重启Agent使本地连接身份明确刷新；设备Token与数据库密码分开管理。

最小监控账号按实际来源限制host，要求SSL；复制查询需要REPLICATION CLIENT。权限模板见[scripts/Grant-MySqlMonitoringAccess.sql](../scripts/Grant-MySqlMonitoringAccess.sql)，示例连接配置见[agent.mysql.example.json](../config/agent.mysql.example.json)。不要求root、业务表读取或写入权限。基础schema列表只显示账户确实可见的部分。测试工具使用root仅创建隔离实验库和复制配置，Agent始终使用独立dbmonitor账号。

新增MySQL字段遵循服务端输出白名单；范围受限用户不取得上游主机、端口、UUID及GTID集合。未知查询与字段不会自动公开。

UUID采用按资源归属区分的策略：`identity.server_uuid`是已授权实例自身的标识，拥有该目标`monitor.read`即可读取，不额外要求SQL诊断权限。`mysql_replication.Source_UUID`指向上游节点，可能属于其他权限范围；未取得全平台`monitor.read`时，连同Source_Host、Source_Port、Retrieved_Gtid_Set和Executed_Gtid_Set一并移除，即使用户有当前实例的`monitor.context.read`也不会开放。当前不会逐一匹配上游授权来局部放开复制元数据。

没有监控权限的目标整体不返回，自身UUID也不会泄露。该策略允许查看已授权实例的自身UUID，不是“隐藏所有数据库UUID”。

## 4. 本机运行：已验证路径

从仓库根目录执行。安装.NET SDK 10.0.402，或使用已准备的`.local/dotnet/dotnet.exe`。安装时需要NuGet网络，运行时无需NuGet。

准备Oracle官方MySQL 8.4.7 Windows ZIP并解压到`.local/mysql/mysql-8.4.7-winx64`。本机已有SDK和数据库发行文件，均放在忽略目录；正式交付不能依赖这些本机文件。

```powershell
.\scripts\Start-MySqlDemo.ps1 -Initialize
```

第一次会构建程序、生成本地CA/证书、随机密码、DPAPI凭据和独立数据目录，初始化两套仅绑定127.0.0.1的MySQL，配置TLS/GTID经典复制，并启动Receiver、Portal和控制台Agent。服务端也只监听localhost。默认端口23306/23307、8443/10081，发现端口已被其他进程使用会拒绝。

初始MySQL目标先以停用状态保存；启动后等待真正的Agent请求声明MySQL能力，再启用这两个初始目标。仅首次准备生成initial-targets-pending标记，后续启动不会重新启用用户停用的目标。若启动连接失败而保留标记，修复Agent连接后可执行MySqlDemo工具的`activate-initial-targets`命令重试；无该标记时命令不改配置。

后续保留状态启动：

```powershell
.\scripts\Start-MySqlDemo.ps1
```

打开`https://localhost:8443/`，账号`demo`。密码由用户在本机读取`.local/mysql-demo/secrets.json`的portalPassword字段，不在聊天或一般文档中抄写。受控本地CA在同目录ca.pem；浏览器首次需按本地测试规范信任该CA。Agent使用准确证书指纹并验证名称和有效期；测试浏览器允许这个本地测试证书，不改变产品的证书策略。

所有运行配置、数据库、私钥、密码和日志在`.local/mysql-demo`，受目录权限保护并被Git忽略。重启复用状态，不重置试用、身份或历史。证书仅用于本地演示，有效14天，到期后需要按受控流程轮换。

停止并保留数据：

```powershell
.\scripts\Stop-MySqlDemo.ps1
```

停止脚本核对进程命令与记录，停止本次应用，再请求固定本机实验端口的MySQL关闭。不会删除数据目录。Agent以控制台后台进程运行；Windows服务安装、gMSA实际访问以及Ubuntu实机部署未在本次验证。

## 5. 测试与真实故障演示

确定本机Demo已运行，再执行：

```powershell
.\.local\dotnet\dotnet.exe run --project tests/DBMonitor.MySqlChecks -c Release
.\.local\dotnet\dotnet.exe run --project tools/DBMonitor.MySqlDemo -c Release -- check-live
.\.local\dotnet\dotnet.exe run --project tools/DBMonitor.MySqlDemo -c Release -- status
```

浏览器回归依赖Python Playwright和Edge；已准备的Python包位于忽略目录：

```powershell
$env:PYTHONPATH = (Resolve-Path .local/browser-python).Path
python tests/check_mysql_demo.py
```

浏览器脚本只访问localhost，创建并停用一个测试监控对象；实际停止测试副本SQL线程，等待告警，并在finally中恢复线程。回归耗时约1–2分钟。截图和完整检查列表位于`.local/mysql-demo`。失败时保留证据，可手工恢复测试线程：

```powershell
.\.local\dotnet\dotnet.exe tools/DBMonitor.MySqlDemo/bin/Release/net10.0/DBMonitor.MySqlDemo.dll stop-sql
.\.local\dotnet\dotnet.exe tools/DBMonitor.MySqlDemo/bin/Release/net10.0/DBMonitor.MySqlDemo.dll resume-sql
```

这两个命令固定操作localhost:23307，使用受保护的本机实验凭据，不能用来操作其他环境。不要在生产库制造故障。

本次实际结果见[验证记录](mysql-demo-validation.md)。普通构建不代表真实数据库、域认证或安装介质已通过验收。

仅验证Portal表单、采集状态、复制展示及规则控件，可运行 `python tests/check_mysql_portal_polish.py`，依赖同一套本地Demo、Playwright和Edge。该脚本不保存配置或停止复制；线程停止、NULL延迟、数值残留等边界通过浏览器内存中的合成快照验证。

`python tests/check_target_engine_form.py`验证已有SQL Server/MySQL实例的类型锁定、禁用控件的提交载荷、编辑草稿返回、新增类型切换及版本提示。该脚本加载工作区JavaScript并拦截目标保存请求，提交只返回浏览器合成配置，不改写运行环境中的实例或凭据；依赖同一套本地Demo、Playwright和Edge。

check-live的独立探针成功后会删除自身缓存、Spool与日志；失败现场通过标记保留7天，下次启动探针时清理到期且没有活动租约的目录。活动探针、无标记的旧版本现场、不相关目录及含链接/损坏标记的目录不会自动删除。`DBMonitor.DemoChecks`使用隔离文件验证这些保留与清理行为。

`python tests/check_portal_modules_live.py`直接访问已部署Portal的真实读取API和全部主要页面，包括备份、告警/通知、接入/诊断、权限、账号/许可及登录退出；不注入静态文件或接口响应，不保存配置或发送通知。2026-12-03整体部署后的906项检查及真实复制故障重测见[全模块验证报告](full-validation-2026-12-03.md)，其中24项Linux专用检查因环境不足单独标记跳过。

引擎能力回归：运行`.local/dotnet/dotnet.exe run --project tests/DBMonitor.EngineCapabilityChecks -c Release`验证合成控制库；本机Demo运行时可执行`python tests/check_agent_engines.py`验证真实Receiver/Portal接口与浏览器。后者只新建一个未绑定的临时Agent并在finally中删除，不保存MySQL目标或改写真实Agent声明；页面上的额外旧版/未上报/新版代理使用内存响应夹具。

旧二进制缓存行为回归使用`.local/dotnet/dotnet.exe run --project tests/DBMonitor.LegacyRollbackChecks -c Release`。它单独编译初始源码提交6bbf68e中未改动的AgentRunner与Models，校验哈希及原始依赖，使用同一数据目录复用新版Assignment；SQL执行和HTTP响应使用夹具，不访问数据库或假称验证历史安装介质。负例复现同Revision/离线保留MySQL缓存，正例确认能力变化后的Revision能使真正旧Runner替换缓存。

最新真实复制故障验收使用`python tests/check_mysql_replication_live.py`：先确认正常，再停止SQL线程核对线程告警与延迟UNKNOWN，恢复后检查第一个健康采样仍未恢复、第二个独立健康采样才恢复。随后用副本测试表的短时读锁阻塞一次主库探针写入，制造实际延迟并验证服务端延迟告警、首页和当前检查展示；再核对延迟UNKNOWN不会恢复已有告警，最终用两次健康采样恢复。仅操作固定localhost:23306/23307及dbmonitor_demo.probe，阈值不变；锁最多三分钟且连接结束会释放，线程在finally恢复。不得用于其他环境。明细和二进制SHA256保存到忽略目录`.local/mysql-demo/replication-live-validation.json`。

`python tests/check_mysql_active_checks.py`是单独的浏览器响应夹具回归，覆盖两条活动告警同时展示、权限、恢复移除及旧Server提示，不做真实故障；它的结果不计作真实MySQL注入证据。

`python tests/check_mysql_unknown_checks.py`验证UNKNOWN在全部/MySQL范围的首页、当前检查、灰色标识及与历史活动告警并存的展示；该脚本仅使用浏览器响应夹具，并在浏览器中加载工作区JavaScript/CSS，不部署运行环境、不提交配置或制造复制故障。已有Portal和活动清单浏览器回归也加载工作区的portal.js、mysql-ui.js、attention-ui.js，以检查本地源代码改动。

## 6. 可选Docker实验环境

本机未安装Docker；以下Compose文件是可复用配置，**尚未实机运行验证**。它与便携Windows主从占用相同端口，必须先停止便携主从，并使用新建的Docker卷。

新执行prepare会生成含容器DNS SAN的测试证书及受保护docker.env。运行：

```powershell
docker compose -f tests/mysql-lab/compose.yaml up -d --wait
docker compose -f tests/mysql-lab/compose.yaml exec mysql-replica bash /lab/configure-replica.sh
```

凭据从忽略目录env文件读取，不放在Compose源码。容器端口仅绑定本机；TLS强制、GTID开启、两个独立卷。Docker镜像拉取与Linux卷权限仍需本机验收；不可把本节当作已验证部署。不要并行启动便携环境的Start脚本。

## 7. 五分钟面试演示

1. 约40秒：说明Agent主动拉任务、按引擎分发、生成统一批次、Spool及ACK；展示架构图和改动文件。
2. 约50秒：在接入配置选择MySQL，说明地址、端口和CredentialRef；强调密码不经过Portal或Assignment。
3. 约50秒：展示版本、UUID、运行时间、连接和QPS，解释首样本和重启后的基线。
4. 约100秒：打开复制页，执行stop-sql；观察SQL线程停止和真实告警，再执行resume-sql，观察独立健康采样后的恢复。
5. 约60秒：展示新旧兼容检查、字段权限过滤及验证记录；明确SQL Server真实域环境、Ubuntu和完整V3不在本次验收范围。

## 8. 变更与回退

开发基于原完整介质1.2.3所记录的Portal1.2.2、Receiver1.1.5、Agent1.2.0源码。没有修改冻结版本清单或生成同版本正式包；正式交付前需确定新的唯一发行号及组件组合。

新增规则采用既有INSERT OR IGNORE，不覆盖客户自定义配置。升级前需要应用、全部SQLite一致性集合、保护密钥及授权安装身份备份。回退旧Server前应停用MySQL目标、停止新Agent，再恢复匹配的升级前应用/状态；旧Portal不理解新增字段/规则，不应只覆盖旧二进制继续使用新配置。

按用户要求将开发分支同步到用户Fork；没有合并到原项目、创建GitHub Release或生成正式安装介质。

## 9. 技术参考

- [MySqlConnector连接选项](https://mysqlconnector.net/connection-options/)：VerifyFull、超时及本地文件载入等选项。
- [MySQL 8.4 SHOW REPLICA STATUS](https://dev.mysql.com/doc/refman/8.4/en/show-replica-status.html)：线程、通道及延迟字段。
- [MySqlConnector版本记录](https://mysqlconnector.net/overview/version-history/)：本Demo锁定2.6.2。
