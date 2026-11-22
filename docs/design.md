# DB Monitor 多数据库监控平台设计

> GitHub 脱敏参考副本（2026-11-22）：部署标识已替换为示例，内部实测附件不公开。此副本不是新的正式手册交付，原版本与验收边界保持不变。

版本：0.2 · 日期：2026-10-23。覆盖 SQL Server、Oracle、MySQL 的产品与架构设计；所有原型页面数据均为模拟。2026-10-25 已实现并部署首期 SQL Server Agent 和 Ubuntu 接收端，真实运行状态见 部署记录（内部归档，未随源码公开）；本文其余部分仍为完整平台设计，不代表所有能力已实现。

## 1. 总体方案

平台采用“统一控制台与公共服务 + 按引擎实现的采集适配器”。统一管理资产、时间序列、告警、权限、通知和采集器；保留各数据库原有的指标、拓扑与认证方式。

- **SQL Server**：继续使用已确定的 Windows 域认证方案，由域内 Windows Service 以 gMSA / 独立域服务账户连接各副本，单独探测 Listener。
- **Oracle**：由能访问数据库网段的 Linux Worker 通过 Oracle 驱动采集，支持服务名、TCPS、凭据/Wallet 引用。按数据库、实例、CDB/PDB 和 DG/RAC 层级发现对象。
- **MySQL**：由 Linux Worker 使用专用监控账户与 TLS 采集，区分实例、schema、复制源/副本和复制通道。
- **后续类型**：PostgreSQL 等引擎通过适配器注册增加。平台自己的 PostgreSQL 存储与“监控 PostgreSQL 数据库”是两个不同用途。

Ubuntu 仍是平台部署中心，现有 2 核 / 8 GB 先做小规模试点。Linux Worker 可以和平台部署在同一 Ubuntu 上，也可按网络区域拆开；Windows 域内 Worker 保留独立部署。新增类型不应迫使全部采集器加域或共享数据库密码。

## 2. 原型调整

产品名改为 **DB Monitor**。全局数据库类型选择贯穿所有页面，包含“全部 / SQL Server / Oracle / MySQL”。原型中的 9 个实例为示意数据：3 个 SQL 实例、3 个 Oracle 实例进程、3 个 mysqld 实例，不代表实际服务器清单或容量承诺。

| 页面 | 主要设计 |
|---|---|
| 运行总览 | 引擎分布、可采集实例、集群/复制关系、活动告警、单实例负载趋势；不同口径的吞吐不合并 |
| 实例目录 | 类型筛选、名称/集群/范围搜索、连接状态、原生指标、数据新鲜度；添加实例保存接入草稿 |
| 集群与复制 | SQL Always On、Oracle Data Guard、Oracle RAC、MySQL 经典复制分别使用专属模板 |
| 性能诊断 | 根据所选实例切换活动负载、原生吞吐、等待、内存/存储与 Top 查询标识 |
| 告警中心 | 统一确认、恢复、静默和通知流程，规则按引擎/拓扑/对象范围配置 |
| 采集与接入 | Windows / Linux 采集器、指派范围、身份、适配器能力和接入配置 |

添加实例表单展示必要差异：SQL Server 使用 Windows 服务身份；Oracle 需要 Service Name、CDB/PDB 范围与凭据/Wallet 引用；MySQL 需要拓扑类型、schema 范围与凭据引用。Oracle 示例默认 TCPS 1522，SQL Server 1433、MySQL 3306 均只是预填值，最终以实际监听配置为准。

“校验表单”只检查字段格式；“保存接入草稿”只保存当前浏览会话，不执行连接，不增加真实被监控实例。界面不要求填写真实密码。

演示情景包含：多数据库性能提醒、全部正常、SQL 辅助副本离线、Oracle 应用延迟、MySQL 复制线程停止、Windows 采集器失联。Windows 失联只使该采集器负责的 SQL 目标变为未知，Oracle / MySQL 的 Linux 采集继续显示新鲜数据。

## 3. 分层架构与扩展接口

可编辑架构图见 architecture.drawio（内部归档，未随源码公开），浏览器图见 architecture.svg（内部归档，未随源码公开）。

| 层 | 组件 | 设计约束 |
|---|---|---|
| 展示层 | React / TypeScript / ECharts（正式开发建议）；当前为无构建依赖的 HTML/CSS/JS 原型 | 共用导航和时间筛选，按 engine / capability 装配页面 |
| 公共 API | ASP.NET Core 10 | 资产、指标、拓扑、规则、告警、通知、权限和审计；不含引擎专属 SQL |
| 存储 / 任务 | PostgreSQL 18 分区表 + BackgroundService | 保留样本质量、对象层级与来源，按指标定义聚合 |
| 采集运行时 | .NET 10 Worker，Windows Service 或 Linux 进程 / 容器 | 超时、限流、心跳、有界缓冲、幂等批量推送和证书身份 |
| SQL Server 适配器 | Microsoft.Data.SqlClient，Windows SSPI | gMSA / 域账户、HADR DMV、Query Store 按需启用 |
| Oracle 适配器 | Oracle 官方支持的 .NET 驱动候选，如 Oracle.ManagedDataAccess.Core | 实施时验证驱动/.NET/Oracle 版本和 TCPS/Wallet 方式；不假设所有客户端认证方式都可用 |
| MySQL 适配器 | MySqlConnector 候选 | 校验实际发行版、认证插件、TLS 与 Performance Schema 能力 |

数据库驱动版本在实施阶段锁定和验证。兼容性清单按版本/发行版建立；MariaDB 不当成 MySQL 完全兼容，Oracle RAC/多租户也不只靠版本号判断。

### 适配器职责

定义 `IDatabaseAdapter` 或等价接口：

1. `ProbeConnection`：验证端点、TLS、身份，返回分层失败原因，不输出连接串和密码。
2. `DiscoverCapabilities`：返回版本、发行版、拓扑、权限、功能启用与许可状态。
3. `DiscoverObjects`：返回实例、数据库、容器、schema、复制通道和关联关系。
4. `CollectMetrics`：按版本化采集清单返回带单位、时间、质量和对象身份的原生指标。
5. `CollectTopology`：返回成员、角色、关系与观测者，不把所有集群归约成单一主/备结构。
6. `CollectEvents`：读取已经启用并授权的诊断源；不自动创建事件会话或打开额外数据库特性。

适配器声明 engine、版本约束、支持的运行系统、驱动依赖、指标目录、所需权限、许可门槛和采样预算。查询作为签名/版本化发布包交付，控制台只能选择已发布的白名单采集项，不向 Worker 下发任意 SQL 或命令。

能力状态使用 `available / unsupported / permission_denied / disabled / license_unconfirmed`。这些状态与正常数值 0 明确区分。尚未实现的适配器标为 planned，不在正式 UI 中显示成已经可运行。

## 4. 数据对象与指标模型

### 4.1 对象层级

| 引擎 | 对象与身份要求 |
|---|---|
| SQL Server | 目标 UUID → 物理实例 → 数据库；AG 使用 group_id / replica_id / group_database_id，另存观察节点 |
| Oracle | 目标 UUID → 数据库部署 → 数据库实例 → CDB/PDB；关联 DBID、DB_UNIQUE_NAME、实例名/INST_ID、CON_ID/PDB GUID 等原生字段 |
| MySQL | 目标 UUID → mysqld → schema；原生 server_uuid、复制通道名、上游 UUID / Group Replication group_name 与成员 |

Oracle Data Guard 主备可以共享 DBID，因此 DBID 不能单独用作主备数据库唯一键；同一 RAC 数据库有多个实例，不能在总览中重复计算数据库容量。CON_ID、INST_ID 可能复用，需记录对象生命周期与部署上下文。SQL 名称、主机 IP、MySQL schema 名称也都不能单独充当平台全局身份。

RAC 和 Data Guard 是两种关系：RAC 的实例共享同一数据库；Data Guard 在不同数据库成员之间传输/应用 Redo。同一个主数据库可以同时属于 RAC 和 DG。示例有 4 个关系组（AG、RAC、DG、MySQL 复制），不能解释成 4 套互不重叠的数据库。

### 4.2 指标契约

每个样本至少携带：`engine`、`adapter_id/version`、`target_id`、`object_id`、`observer_id`、`metric_key`、`unit`、`kind`、`dimensions`、`collected_at`、`received_at`、`quality`、`value`、`baseline_id`。连接认证配置与指标分离，样本不含凭据。

命名空间示例：

- `common.target_reachable`、`common.collector_heartbeat_age_seconds`：确实可统一的操作性指标。
- `sqlserver.batch_requests_per_second`、`sqlserver.ag.redo_queue_kib`。
- `oracle.execute_count_per_second`、`oracle.dg.apply_lag_seconds`、`oracle.rac.gc_wait_ms`。
- `mysql.queries_per_second`、`mysql.replication.applier_running`、`mysql.threads_running`。

单位可统一成 seconds / bytes 等标准单位，但语义不同的指标不得只因单位相同而合并。数据库与实例聚合须声明作用域和去重规则；分位数、比率和平均延迟必须保留原始分布或分子/分母，不能求“平均值的平均值”。

| 页面概念 | SQL Server | Oracle | MySQL | 是否跨引擎相加 |
|---|---|---|---|---|
| 原生吞吐 | Batch Requests/sec | execute count 增量/sec | Queries 增量/sec，可能含存储程序内部语句 | 否 |
| 活动负载 | 有活动请求的用户会话 | ACTIVE 用户会话 | Threads_running | 否 |
| 内存 | SQL 进程/引擎相关内存 | SGA / PGA | InnoDB buffer pool / mysqld 进程另列 | 否 |
| 复制情况 | 发送/重做队列、同步健康 | Transport / Apply lag | 通道、接收/应用线程、worker 错误、GTID 与延迟 | 按类型判定 |
| Top 查询身份 | Query Hash / Plan Hash | SQL_ID / PLAN_HASH_VALUE + 容器/实例 | DIGEST + schema | 不跨引擎匹配 |

进程 CPU 和磁盘指标可以使用单独主机模块，但多实例共用一台主机时需按 host_id 去重。未接入主机模块时显示“未接入”，不把数据库内部累计 CPU 误当成主机 CPU 百分比。

## 5. SQL Server 适配器

保留前版 SQL 设计中的权限、AG 采集、计数器差分和告警口径，详见 [SQL Server 专项设计](sqlserver-design.md)。现有只读检查脚本和授权模板仍只适用于 SQL Server，不用于 Oracle/MySQL。

- SQL Server 2022 核心性能/HADR 查看权限使用 `VIEW SERVER PERFORMANCE STATE`，元数据与库级/历史权限分别授予。
- 连接每个物理副本，本地状态优先；Listener 独立探测。
- 异步副本 SYNCHRONIZING 可以正常；数据失联为未知，不沿用过期绿色健康。
- Wait Stats、文件 I/O、执行统计采用窗口差分，实例重启/清零/缓存逐出后重建基线。
- 完整 SQL、Query Store、备份/Agent 历史与 Windows/WSFC 根据授权和能力开关接入。

## 6. Oracle 适配器

### 基础指标与权限

以只读实时视图为基础，按需访问 V$ / GV$ 实例、会话、系统统计、系统事件、SQL 区域和数据库状态，以及被授权的表空间/数据文件/容器元数据。实际授权使用底层 V_$ / GV_$ 对象的定向 SELECT 或 DBA 提供的只读接口，按 Oracle 版本验证；不默认授予 SYSDBA、SELECT ANY DICTIONARY 或宽泛管理员权限。

CDB 根与 PDB 连接的可见范围不同。共同用户/本地用户、容器访问和 PDB 状态单独发现；根容器有权限不等于所有 PDB 数据完整可见。未读取的 PDB 或无权查看的实例要标注缺失。

基础性能：活动会话、连接、执行次数、DB time、CPU time、逻辑/物理读、Redo 速率、SGA/PGA、等待、长事务、表空间及临时/Undo 压力。DB time 是累计数据库活动时间，并发情况下每秒可大于 1 秒，不等于墙钟耗时。

SQL 区域统计按实例、容器、SQL_ID、child/plan 与生命周期取增量后聚合，不能把多个 RAC 实例或不同 PDB 的同名 SQL 草率合并。

### 高可用

- Data Guard：DB_UNIQUE_NAME、数据库角色、保护模式、打开模式、Transport lag、Apply lag、应用/传输进程状态、归档缺口和观测时间。具体进程视图按版本选择。
- 持续检查 DATUM_TIME / TIME_COMPUTED 和样本新鲜度。停止更新的 lag=0、NULL、没有新 Redo 的静止值不能证明健康；Apply 停止应单独报警。
- RAC：逐实例状态、服务、实例间等待和负载；SCAN/服务探针补充应用入口可用性。仅连接 SCAN 不能保证每个实例都已被观察。
- ASM / Clusterware 详细状态按单独权限或本地模块扩展，不能声称基本数据库账户已经覆盖所有 OS/集群状态。

### 高级诊断能力

AWR、ASH、ADDM、SQL Tuning / Real-Time SQL Monitoring 等能力涉及版本、授权与许可条件，默认关闭。不能因为视图可 SELECT、参数已开启或机器上已有功能，就自动认定许可充足。实现阶段逐项核对实际合同/许可和 Oracle 对应版本文档；普通实时采集也维护明确的许可排除清单。

物理备库示例为 MOUNTED + Redo Apply，不假设具备 Active Data Guard 只读查询能力。只读打开、备份和更深入诊断分别作为能力发现结果展示。

## 7. MySQL 适配器

- 以实例状态变量、已启用且有权限访问的 Performance Schema、schema 元数据和复制状态为基础。MySQL 版本、发行版、认证插件和采集表结构分别检测。
- 独立监控账户限制来源；以具体采集项的最小权限配置 PROCESS、REPLICATION CLIENT 和定向视图权限（仅在需要时授予）。不使用 root，不默认授予业务 schema 数据读取权限；精确授权以实际版本查询测试为准。
- 指标包括 Threads_connected/running、连接上限、Queries/Questions 原生计数、事务、InnoDB 缓冲池、脏页、日志写入、锁等待、死锁计数与 digest 摘要。计数器需要区分累计、瞬时、版本差异。
- Performance Schema 的 instruments/consumers 未启用时显示 disabled；不自动启用重型采集，不擅自打开 general_log 或 slow_query_log。
- Top 查询使用 digest 统计的区间增量，标识包含 schema；摘要容量截断/逐出、统计清零、mysqld 重启与 uptime 重置需要重建基线。
- 经典复制按源实例和每个 channel 分别采集 receiver/applier、workers、last error、GTID 与延迟。Seconds_Behind_Source 只是有条件的延迟观测，不能单独证明复制健康；线程停止时不能把 NULL 显示为 0。
- 半同步还需检查实际启用与当前回退状态。Group Replication / InnoDB Cluster 后续使用独立模板，按 group_name、成员状态、view/quorum、单主/多主角色、应用队列及 Router 入口检查，不能套用普通一主多从模板。

## 8. 采集、存储与告警公共能力

### 采样和可靠性

可用性/拓扑/心跳默认 15 秒，普通性能 60 秒，容量和资产 300 秒。每个目标最多一个并发查询，初始采集器目标并发 2，连接超时 5 秒、查询超时 10 秒；不同驱动的超时/取消机制在实现阶段验证。查询超时、权限拒绝和不支持分别记录。

有界离线缓冲 512 MiB / 最长 24 小时，采集器证书独立管理，批次 1 MiB / 1,000 样本上限。每批次 `(collector_id,batch_id)` 幂等，只有持久化事务完成后确认；历史补传不作为新鲜当前状态。单个适配器失败不能拖住其他引擎的心跳。

Oracle STARTUP_TIME、SQL 实例启动时间、MySQL uptime、统计对象生命周期参与 baseline_id。空值、负差分、计数器重置与不完整观测均不能补零或制造尖峰。

### 数据与容量

公共表包括 collectors、targets、objects、topology_relations、metric_definitions、分区 metric_samples、rollups、capabilities、alert_rules/instances/events、notification_outbox、audit_log、ingestion_batches。engine-native GUID、容器、通道和其他扩展字段保存在结构化字段 / 有界 JSONB 中。

默认保留：普通原始性能 7 天、拓扑事件 30 天、5 分钟聚合 90 天、1 小时聚合 365 天。Oracle RAC/PDB 和 MySQL digest/channel 会增加维度，不能沿用仅按 SQL 实例数量估算的容量；需运行 24–72 小时观察表/索引、WAL、离线缓冲和备份增长。

2 核 / 8 GB 仅是初始试点规格，页面展示的 9 个模拟实例不代表该规格的负载验收结果。专用持久数据盘的确认和使用条件仍见 环境核查（内部归档，未随源码公开）。

### 告警

公共规则覆盖目标不可达、采集失联、数据过期、平台存储/通知失败。引擎规则覆盖 AG 同步/暂停、DG 传输与应用、RAC 成员/服务、MySQL 通道/worker、各引擎特有容量与性能。

去重键包含 engine、规则、目标、对象和关系/通道身份。确认不等于恢复；UNKNOWN 不推进正常或异常持续计时；恢复至少需要两个有效健康样本。采集器失联只影响它指派的目标，并抑制由同一失联导致的重复数据库连接告警。

通知、RBAC、维护窗口和审计在平台层统一实现。各引擎采用独立阈值、默认值与采集新鲜度要求，不建立一个通用“复制延迟”阈值覆盖所有高可用机制。外部通知仍需明确渠道和接收对象后启用。

## 9. 实施顺序与验收

1. **平台框架 + SQL Server**：完成通用对象、指标和适配器契约，使用现有 Windows SQL 测试环境实现首个适配器，保留域认证条件。
2. **MySQL 基础 + 经典复制**：验证 Linux Worker、TLS/认证、版本与 Performance Schema 能力，打通跨引擎隔离和过滤。
3. **Oracle 基础 + DG/RAC**：按实际版本/拓扑/许可确定范围，验证 CDB/PDB 和实例/数据库去重。
4. **增强功能**：备份、作业、主机指标、GR/InnoDB Cluster、获得授权的高级诊断，再增加其他引擎。

验收需要覆盖：全部类型筛选联动；错误引擎不能加载另一种 SQL；一个采集器/适配器失败不影响其他引擎；RAC 不重复累计数据库容量；DG 延迟过期不报健康；MySQL 应用线程停止而接收线程正常时仍告警；各引擎计数器重置无负速率；SQL 文本与密码默认不采集；高级许可功能未确认时不查询相关视图；样本无法越权写入其他目标。

目前仅交付原型与设计。后台部署、真实数据库连接、真实权限与许可验证、性能开销和故障切换演练仍属于后续实施工作。

## 10. 接入信息

本次修改不依赖 Oracle/MySQL 实际服务器信息。后续接入时需要版本/发行版、网络端点、拓扑、服务名或复制通道、监控权限和证书/凭据管理方式，详见 待补充信息（内部归档，未随源码公开）。此前 SQL Server 副本、Listener、域内采集机与服务身份的待确认项仍然有效。
