# SQL Server 专项设计

> GitHub 脱敏参考副本（2026-11-22）：部署标识已替换为示例，内部实测附件不公开。此副本不是新的正式手册交付，原版本与验收边界保持不变。

保留自 v0.1 的 SQL Server 专项内容 · 日期：2026-10-23。

本文件描述 SQL Server 的域认证、权限、Always On 与性能采集细节。**当前平台总体设计以 [多数据库设计 v0.2](design.md) 为准**；以下 Windows-only 架构图仅示意 SQL Server 分支，公共平台、配置结构和原型已扩展为多引擎。

## 1. 方案结论

建设一个中文 Web 监控平台，Ubuntu 集中运行控制台、API、历史数据存储和告警任务。域内 Windows 采集服务使用 Windows 集成身份验证，分别连接 SQL Server 的各个物理实例，采集后通过 HTTPS 向 Ubuntu 推送数据。

用户已确认只能使用 Windows 域认证，因此默认采用 **Windows Service + gMSA（组托管服务账户）**。不要求 Ubuntu 加域，不把已有 Windows 管理员密码写入应用配置。若暂时没有 gMSA，可使用独立的普通域服务账户，由 Windows 服务管理器保存其凭据。

现有 Ubuntu 2 核 / 8 GB 作为 1–5 个 SQL 实例的试点。优先交付 Always On 状态、数据库性能、阻塞、历史趋势和页面告警；主机细节、Query Store 和通知渠道按权限与需求逐步接入。

**这次的页面是交互原型，所有运行指标都是演示数据。文档和脚本不代表后台服务已实现或部署。**

## 2. 监控对象与功能边界

| 页面 / 模块 | 使用者可以看到或完成的事情 | 首期范围 |
|---|---|---|
| 全局总览 | 实例在线率、AG 健康、异常数据库、活动告警、采集新鲜度 | 必须 |
| Always On | AG→副本→数据库拓扑、主辅角色、同步方式、连接与同步健康、队列、切换记录、Listener 探测 | 必须 |
| 实例性能 | 批处理速率、连接数、SQL 内存、主要等待、文件 I/O 延迟趋势 | 必须 |
| 数据库性能 | 状态、容量、文件增长、数据/日志 I/O、事务/日志压力、TempDB | 核心指标必须，部分数据库级查询按权限启用 |
| 阻塞与慢查询 | 阻塞链、最长等待、Top CPU / 逻辑读 / 总耗时查询、Query Hash | 必须；完整 SQL 文本和执行计划默认关闭 |
| 备份与作业 | 各节点备份历史聚合、RPO 对照、SQL Agent 作业失败 | 第二步，需要 msdb 定向权限 |
| Windows / WSFC | 主机 CPU/内存/磁盘、SQL 服务、集群节点/资源/见证状态 | 第二步，可选本地采集模块 |
| 告警中心 | 活动、确认、恢复、静默、维护窗口、历史、规则配置 | 页面告警必须，外部通知按指定渠道启用 |
| 资产与采集器 | 实例配置、能力/权限检查、版本、心跳、积压、最后成功采集时间 | 必须 |

平台负责观察、诊断线索与告警。首期不提供数据库故障转移、KILL 会话、执行任意 SQL、修改索引或重启服务等操作按钮。

## 3. 系统结构与技术选择

架构源文件：`architecture.drawio`。逻辑路径如下：

```mermaid
flowchart LR
  subgraph WIN[Windows 域内]
    AG[SQL 各副本 / Listener]
    COL[Windows 采集服务\n域身份 / SSPI]
    OS[可选主机与 WSFC 模块]
    COL -->|逐节点只读 TDS + TLS| AG
    OS -->|主机状态| COL
  end
  subgraph UB[Ubuntu 监控平台]
    ING[HTTPS 入口 / API]
    DB[(PostgreSQL)]
    RULE[告警与聚合任务]
    UI[中文 Web 控制台]
    ING --> DB
    DB --> RULE
    UI --> ING
  end
  COL -->|出站推送 / 采集器独立证书| ING
  RULE -->|配置后启用| NOTIFY[通知渠道]
```

| 组件 | 建议技术 | 原因 |
|---|---|---|
| Windows 采集器 | .NET 10 LTS Worker Service + Microsoft.Data.SqlClient | 原生 Windows Service / SSPI，支持 gMSA 与 SQL Server 驱动 |
| 后端 | ASP.NET Core 10 + BackgroundService | 与采集器共用数据契约；初期一个应用进程即可承载 API、聚合与规则执行 |
| 前端 | React + TypeScript + ECharts | 自定义 AG 拓扑、阻塞链和性能页面；支持中英文与时间区间 |
| 存储 | PostgreSQL 18，原生分区 + JSONB 快照 + 聚合表 | 试点减少服务数量；保留配置、事件和采样历史，后续按规模拆分时序存储 |
| 入口 | Nginx，HTTPS | 静态资源与 API 代理；浏览器和采集器可使用不同域名/入口策略 |
| Ubuntu 运行 | Docker Compose，持久卷映射到专用数据盘 | 部署与升级可重复；固定经过验证的镜像版本和摘要 |
| Windows 运行 | 受签名发布包 / Windows Service，由域管理员部署 | 服务重启恢复、独立身份、单机离线缓冲 |

不在现有 2 核试点上同时引入 Kafka、Redis、Elasticsearch 或 Kubernetes。若现有企业已经使用 Prometheus/Grafana，可增加只读 `/metrics` 输出和大盘对接，核心 AG 关联逻辑仍由平台处理。

## 4. Windows 域认证和权限

### 4.1 推荐连接方式

1. 选择一台能访问所有 SQL 副本的域成员 Windows 主机运行采集器；优先独立采集机。测试阶段也可放在 SQL 节点上，但必须限制资源并独立显示采集器故障。
2. 采集服务运行在 gMSA 身份下；AD 管理员配置允许读取托管密码的主机、所需 KDS/gMSA 前提与“作为服务登录”权限。普通域服务账户是可行替代，不使用个人管理员账户作为长期服务身份。
3. 使用 FQDN 和明确的实际 TCP 端口连接节点；`Integrated Security=true; Encrypt=true; TrustServerCertificate=false`。命名实例建议固定端口，减少对 SQL Browser 的依赖。
4. SQL 服务对应的 `MSSQLSvc/FQDN:port` SPN、DNS、时间同步和证书 SAN 要正确。Kerberos/NTLM 实际结果记录在能力检查里；组织要求 Kerberos 时必须以 `auth_scheme=KERBEROS` 验收。
5. 采集器直接以自身服务身份访问 SQL，不转发 Web 用户凭据，不依赖双跳委派。浏览器登录与数据库采集身份分别管理。
6. Linux 直接使用 Kerberos + keytab 也可实现，但需要域 DNS/KDC、SPN 和票据续期配置；在已有 Windows 域环境下不作为首期默认路径。

### 4.2 分层授予只读权限

权限在**每个 SQL 物理实例**上分别配置，AG 不自动同步登录名或服务器权限。

| 范围 | 建议权限 / 接入方式 | 限制 |
|---|---|---|
| SQL 2022 核心性能与 HADR DMV | Windows 组登录 + `VIEW SERVER PERFORMANCE STATE` | SQL 2019 及更早对应 `VIEW SERVER STATE`；逐个采集查询核验 |
| AG 副本及对象元数据 | `VIEW ANY DEFINITION`；数据库清单视权限配置 `VIEW ANY DATABASE` | 元数据可见范围较广；若不能接受，改为 DBA 提供证书签名的定向只读存储过程 |
| 数据库级性能 / Query Store | 为指定数据库建立用户映射并授予所需性能查看权限；SQL 2022 通常为 `VIEW DATABASE PERFORMANCE STATE`，以具体视图要求为准 | 不授予业务表 `db_datareader`；只读/不可读辅助库不适用的查询显式跳过 |
| 备份和 SQL Agent 历史 | DBA 提供 msdb 定向只读视图或签名存储过程 | 不默认授予可启动/管理作业的角色；只取得已约定的历史字段 |
| Windows 性能 / 事件 | 本地模块按需使用 Performance Monitor Users、Event Log Readers 等 | 权限按采集项测试，不以常驻管理员作为默认条件 |
| WSFC 详细状态 | FailoverClusters 模块 + 集群只读访问，或每节点受控采集 | SQL DMV 能反映的集群状态不等于完整的 Windows 资源/见证监控 |

`Grant-MonitoringAccess.sql` 是核心服务器范围的 DBA 模板。执行后仍应以**实际服务身份**运行预检查，不把“管理员可以查询”当作采集器已具备权限。库级、msdb 和 OS 权限单独登记。

## 5. Always On 的采集与判定

### 5.1 采集模型

- 固定登记并轮询每个副本。Listener 仅作为客户端连接入口的独立探针，探针连接成功后记录实际落点、数据库名和耗时。
- 配置来自 `sys.availability_groups`、`sys.availability_replicas`、`sys.availability_databases_cluster` 和 `sys.availability_group_listeners`。
- 状态来自 `sys.dm_hadr_availability_replica_states`、`sys.dm_hadr_database_replica_states`、`sys.dm_hadr_cluster` 等。
- 每条记录包含 `observer_instance_id`、AG `group_id`、`replica_id`、`group_database_id`、是否本地观测、采集时间和接收时间。数据库名称只做显示，不作为跨副本唯一键。
- 副本本地状态作为该节点的主要证据。主副本能看到的远端状态是补充，不能因为主副本不可达就宣称所有辅助副本故障。辅助副本的 DMV 可见范围不同，未返回远端记录不等于远端离线。
- 角色与配置在切换期间可能短暂不一致：显示“切换中 / 观测不一致”，保留每个节点的采集时间；不得把混合时刻的快照拼成一个虚假的确定状态。

### 5.2 展示指标

AG 名称、集群类型、基本/分布式 AG 标志、主副本、副本数、同步/异步模式、故障转移模式、连接状态、运行状态、同步健康、数据库同步状态、暂停原因、日志发送队列、重做队列及速率、最近提交/加固时间、Listener DNS/TCP/TDS 状态。

SQL Cluster Type 为 NONE、EXTERNAL 或不同拓扑时，不套用 WSFC 见证/仲裁逻辑。分布式 AG 的转发器和跨 AG 关联作为独立能力标记，发现后扩展模型，不假设它就是普通双节点 AG。

### 5.3 需要避免的错误

1. **异步副本 `SYNCHRONIZING` 可以是正常状态。** 同步模式应结合健康、连接、暂停状态、持续时间与业务目标判断；异步副本不能仅因未达到 `SYNCHRONIZED` 报警。
2. **发送队列 / 发送速率是粗略清空时间，重做队列 / 重做速率是粗略追赶时间。** 它们不等于承诺的 RPO / RTO；速率为零、空值或过期时估计值为“不可估算”。
3. `secondary_lag_seconds`、最后提交时间差只能作为带条件的参考；副本暂停、长时间无事务、时钟偏移、版本差异或远端状态滞后时，不能把零或 NULL 当作“无延迟”。
4. 健康状态必须附带新鲜度。采集失联显示 UNKNOWN/过期，不保留绿色“正常”，也不把缺失值填成 0。
5. 15 秒轮询只能提供“检测到切换”的时间范围；要获得准确的切换/死锁事件细节，应另行读取既有 AlwaysOn_health / system_health 扩展事件或批准新增事件会话。平台不自动创建或修改 XE 会话。

## 6. 性能指标、来源与采样口径

| 指标组 | 主要数据源 | 频率 | 口径和边界 |
|---|---|---|---|
| 实例在线、角色、同步与队列 | SQL 连接探针、HADR DMV | 15 秒 | 登录超时、查询超时、权限不足分别记录 |
| 阻塞 / 活动请求 | `sys.dm_exec_requests`、`sys.dm_exec_sessions`、`sys.dm_os_waiting_tasks` | 15 秒 | 支持睡眠中的头部阻塞者；负 blocking_session_id 表示特殊拥有者，不能作为普通会话编号 |
| 连接数、内存 | `sys.dm_exec_sessions`、`sys.dm_os_process_memory`、`sys.dm_os_sys_info` | 60 秒 | SQL 进程内存与主机内存分开；不把 SQL 请求 CPU 求和冒充主机 CPU 使用率 |
| 批处理/事务/编译速率、PLE | `sys.dm_os_performance_counters` | 60 秒 | 按 `cntr_type` 区分瞬时值、累计值、分子/基数；比率型计数器正确匹配 base |
| 等待统计 | `sys.dm_os_wait_stats` | 60 秒 | 累计值做区间差分，排除已定义的空闲等待；保存过滤清单版本 |
| 文件读写和延迟 | `sys.dm_io_virtual_file_stats`、`sys.master_files` | 60 秒 | 区间 `Δio_stall_read_ms / Δnum_of_reads`，无 I/O 显示 N/A，按 I/O 次数加权聚合 |
| 数据库状态/容量 | `sys.databases`、`sys.master_files`，授权的库内空间视图 | 60/300 秒 | 文件分配量、已用量、卷剩余空间各有口径；max_size=-1 不等于实际磁盘无限 |
| 日志 / TempDB | `sys.dm_db_log_space_usage`、`tempdb.sys.dm_db_file_space_usage` 等 | 60 秒 | 权限和数据库可读性决定是否支持；单项失败不终止整轮 |
| Top 查询 | `sys.dm_exec_query_stats` | 60 秒 | 按 Query Hash / Plan Hash 与计划生命周期取区间增量；不把缓存生命周期累计值称为“最近一分钟慢 SQL” |
| Query Store | 已启用库的 Query Store 视图 | 60/300 秒 | 尊重现有 interval、capture mode 与存储限制；不自动开启 Query Store |
| 备份/作业 | 各副本 msdb 的已授权历史接口 | 300 秒 | AG 备份可在辅助节点发生，需聚合所有副本，区分 full/diff/log/copy_only 和恢复模式 |
| 主机/WSFC | Windows 性能计数器、CIM、服务、集群模块 | 30/60 秒 | 可选模块；不具备访问能力时显示“未接入” |

累计计数器使用实例启动时间和对象生命周期标识重建基线。服务重启、计划逐出、等待统计清零或负差分时，跳过该区间并标注“基线重置”；下一次有效样本再恢复速率。首个样本没有速率。采样实际间隔用采集器单调时钟，不假设永远刚好 60 秒。

只采集 Top 20 查询；首期只保存 hash 与数值指标，不调用 `sys.dm_exec_sql_text` 传输完整原文。后续若启用文本，使用专门权限、脱敏规则和较短保留期，且不把 SQL 文字加入指标标签。

## 7. 告警规则与状态机

以下阈值是试点起始值，接入真实负载和业务 SLO 后调优。

| 告警 | 起始条件 | 级别 / 防抖 |
|---|---|---|
| SQL 实例不可达 | 采集器心跳健康，但同一目标连续 3 次连接失败 | P1；约 45 秒 |
| 采集器失联 | 超过 60 秒无心跳 | P1；目标状态变 UNKNOWN，不批量宣称所有数据库宕机 |
| HADR 采集失败 | 心跳正常但 HADR 查询连续失败或超过 2 个周期无新样本 | P2；指出权限、超时或不支持原因 |
| 副本断连/数据移动暂停 | DISCONNECTED 或 is_suspended=1 持续 30 秒 | P1；记录 suspend_reason |
| 同步副本异常 | SYNCHRONOUS_COMMIT，非预期过渡且同步健康异常持续 60 秒 | P1；角色切换宽限与维护窗口可配置 |
| 发送/重做积压 | 队列持续增长，或有效追赶估计超过 120 秒且持续 5 分钟 | P2；零速率且积压持续时触发单独“无法推进”规则；阈值按库配置 |
| Listener 不可用 | DNS/TCP/TDS 探针连续 3 次失败 | P1；保留分层错误，不能归因于单一副本 |
| 阻塞 | 最长阻塞超过 60 秒并连续两个样本 | P2；超过 300 秒升级 P1 |
| I/O 延迟 | 5 分钟加权读或写延迟 >20 ms，且样本 I/O 数达到配置下限 | P2；不以单次极低吞吐尖峰告警 |
| 日志/磁盘容量 | 日志使用 >85% 或持久卷使用 >85% 持续 5 分钟 | P2；>95% 升 P1；区分百分比、剩余字节和增长上限 |
| 主机 CPU | 已接入主机采集且连续 5 分钟 >85% | P2；SQL 核心采集未接入主机时不启用 |
| 数据库状态异常 | 已登记生产/测试目标库进入 SUSPECT、RECOVERY_PENDING 等 | P1；排除恢复操作/维护中明确声明的状态 |
| 备份过期 / 作业失败 | 按数据库备份策略和作业级别 | P1/P2；未配置策略时展示历史，不凭统一周期误判 |
| 监控平台自身异常 | 入库失败、磁盘低水位、通知持续失败、采集积压 | P1/P2；单机整体故障由平台外部探针发现 |

规则状态：`正常 → 待触发 → 触发 → 恢复待确认 → 正常`。连续时间只累计新鲜有效样本，数据缺失进入 UNKNOWN，不推进触发或恢复计时。采集恢复后的补传历史用于图表与审计，不重放成当前的新告警。

确认（acknowledge）表示已有人处理，不代表问题解决。静默只抑制通知，不删除事件。恢复需要至少两个有效健康样本。告警按规则、实例、AG、副本、数据库身份去重；角色切换产生单独事件并短时抑制相关衍生通知，同时保留原始异常证据。

通知渠道尚未确定。首期实现页面告警和通知 outbox，外发采用可追踪重试、幂等键与失败队列；仅在明确配置渠道、接收对象后启用。

## 8. 数据结构、接口和容量

### 8.1 核心实体

| 表/实体 | 内容与标识 |
|---|---|
| collectors / targets | 采集器身份、指派目标、版本、心跳、能力与权限状态；目标 UUID 稳定，不用 IP 作唯一主键 |
| availability_groups / replicas / ag_databases | SQL 原生 GUID + 所属部署/集群范围；保留配置有效期与删除墓碑 |
| metric_samples | 按日分区；target_id、collected_at、received_at、family、dimensions、values、quality、source；每对象一条有界快照，避免每个数值一行的无谓膨胀 |
| topology_snapshots / role_events | 观测者、角色变化、发现与失效时间，保留原始证据 |
| query_snapshots | hash/计划生命周期、区间执行次数与 CPU/耗时/读写；Top N，有独立保留期 |
| rollups_5m / rollups_1h | min/max/avg/count；对 I/O 延迟等加权指标保留分子与分母，不做“平均值的平均值” |
| alert_rules / alert_instances / alert_events | 规则版本、状态、去重键、首次/最后发生、确认/恢复操作 |
| notification_outbox / audit_log | 投递结果、重试与管理操作审计；不记录密码或完整连接串 |
| ingestion_batches | collector_id + batch_id 幂等键、接收时间、样本数；幂等键保留时间大于最大补传窗口 |

采样和批次幂等标识在一次事务中提交；只有成功提交后才 ACK。重复批次返回已接收结果。分区和清理任务必须兼容延迟补传：超出保留期的样本明确拒收并计数，不能悄悄丢弃。

### 8.2 接口草案

- `POST /api/v1/ingest/batches`：每采集器独立证书认证，批次含 schema_version、batch_id、collector_id、source_time、能力状态与 samples。
- `POST /api/v1/collectors/heartbeat`：版本、目标状态、spool 占用、时钟偏差与采集错误统计。
- `GET /api/v1/overview`、`/instances`、`/availability-groups/{id}`：返回数值、状态、最后成功时间与质量标识。
- `GET /api/v1/metrics`：受限的目标/指标白名单、时间范围与分辨率；服务端控制最大序列与数据点数。
- `GET /api/v1/alerts`；`POST /api/v1/alerts/{id}/acknowledge`；静默和规则修改由 Operator/Admin 权限控制。

采集 API 只接受该采集器获准的 target_id，限制 1 MiB/批、1,000 个样本/批、维度和时间跨度；不允许采集器任意注入其他节点数据。远程配置下发只包含版本化白名单采集项和周期，不下发任意 SQL/PowerShell 命令。

### 8.3 资源和保留建议

试点预算：PostgreSQL 约 2–3 GB 内存，API/任务约 1–1.5 GB，入口较少，剩余供 OS 和文件缓存使用；这是规划预算，需要实测验证。CPU 高时优先延长 Top 查询和容量清单周期，保留 HADR 心跳优先级。

默认：普通性能原始样本 7 天、AG 状态/事件 30 天、Top 查询 7 天、5 分钟聚合 90 天、1 小时聚合 365 天、审计 180 天。分别设置数据盘低水位和数据库增长告警。

估算示例：5 实例 × 每实例 10 个快照对象 × 1,440 次/天 × 每快照 2 KiB ≈ **141 MiB/天基础快照**；HADR 15 秒数据、Top 查询、索引、WAL、备份和聚合另计。不能直接把这个数当成最终磁盘需求。运行 24–72 小时后以 PostgreSQL 实际表/索引增长、WAL 与备份量推算保留期。

## 9. 采集可靠性与访问控制

- 每目标最多一个查询并发，采集器默认最多两个目标并发；连接超时 5 秒、查询超时 10 秒，带随机抖动和失败退避。周期重叠时跳过积压轮次，不能无限排队。
- 可选模块失败独立上报。权限错误显示“无权限”，不支持的版本显示“不支持”，未启用功能显示“未启用”，这些状态与“健康”区分。
- 本地缓冲上限 512 MiB / 最长 24 小时，先到者为准；受 Windows ACL 保护，可用 DPAPI 加密。服务器只在事务提交后确认。磁盘满时显式记录丢样和时间区间，不把缺口填成平滑曲线。
- 统一使用 UTC，页面显示 Asia/Shanghai。保留源时间与接收时间，时钟偏移超限单独提示；时钟异常数据不参与“当前状态”的可靠判定。
- 采集器使用独立客户端证书，私钥保留在 Windows 证书存储且仅服务身份可读；支持注册、撤销与轮换。浏览器登录采用现有 OIDC/Entra ID/AD FS（如果具备），否则先使用本地账号与 Viewer/Operator/Admin 角色。
- HTTPS 入口与 SQL 连接均默认验证证书。不在公网开放 PostgreSQL，不把 SQL 1433 对公网开放作为监控前提。采集器只需要主动发起连接到指定 SQL 端口、域服务和 Ubuntu HTTPS。
- 监控平台持久库、配置和审计备份到独立存储，进行恢复演练。单台 Ubuntu 仍是监控平台的单点，需要平台之外的探针检查存活，否则整机故障时无法自己发出告警。

## 10. 分阶段实施与验收

### 阶段 A：环境准备

补全各副本与 Listener；确定域内采集机、服务身份和权限；用只读脚本分别验证各节点，确认 TLS/SPN、实际端口与可见范围。确认数据盘用途后再规划文件系统与持久卷；安装和磁盘配置属于之后的部署工作。

验收：实际服务身份可访问每个目标；权限缺失可解释；域内到 Ubuntu 的 HTTPS 路径可用；有可恢复的持久数据目录。

### 阶段 B：可用的监控闭环

实现并部署 Windows 采集器、API、存储、概览、AG 拓扑、基础性能和页面告警；默认不启用完整 SQL 文本。

验收：界面显示真实数据及采集时间；任何节点无法采集都会进入错误或未知状态；存储、聚合和告警端到端运行。当前 HTML 原型不属于此验收结果。

### 阶段 C：诊断与运维增强

接入阻塞链、Top SQL、Query Store（已有授权时）、备份/作业、Windows/WSFC 和指定通知渠道，增加维护窗口、角色权限、审计与备份恢复。

### 必须覆盖的验收场景

| 场景 | 预期结果 |
|---|---|
| 正常同步 + 正常异步副本 | 两种模式均正确显示，正常异步 SYNCHRONIZING 不误报警 |
| 计划内主辅切换 | 逐节点发现新主副本，Listener 重新连接，保留观测时间范围；登录/权限在新主节点仍有效 |
| 某副本不可达 / 暂停数据移动 | 独立识别节点和数据库，队列、连接和暂停告警符合配置 |
| 采集器停止而 SQL 健康 | 采集器失联告警，目标 UNKNOWN，不批量制造数据库宕机告警 |
| 撤销一项 DMV 权限 | 对应指标显示无权限，其他采集继续；能力页可定位缺失权限 |
| SQL 重启 / 计数器清零 | 基线重建，不产生负速率或巨大的性能尖峰 |
| 源时间偏移 / 延迟补传 | 历史补齐但不伪造当前健康、不补发过期性能告警 |
| CPU/I/O 负载与阻塞测试 | 页面数值可与同时间窗口 SSMS/性能计数器对应；测试负载只在明确选定的测试库执行 |
| Ubuntu 重启 / 网络中断 | 服务恢复、缓存有界、幂等入库；无法补齐的区间如实显示缺口 |
| 错误证书 / 越权 target_id / 重复批次 | 拒绝不可信或越权数据；重复批次不重复入库和告警 |
| 备份恢复 / 数据盘满 / 通知失败 | 实际验证恢复路径和失败告警；整机故障由外部探针发现 |

计划切换、暂停数据移动和制造阻塞是测试动作，实施时须明确选定测试环境和窗口；本轮没有执行这些动作。性能目标暂定：常规采集期间 SQL CPU 平均增量控制在 1–2 个百分点以内，实际阈值需在业务可接受窗口测量，不能在尚未接入时承诺。

## 11. 当前待补充的决定性信息

优先补全：**各副本/Listener 的 FQDN 与实际端口；域内采集器放在哪台 Windows 上；gMSA 或域服务身份及 DBA 授权安排**。告警渠道、规模和保留期可以按前述默认值先推进。详见 `requirements.md`。

## 12. 设计参考

下列 Microsoft 官方文档的权限部分已在本次设计中核对（SQL Server 2022）：

- [sys.dm_hadr_availability_replica_states](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-hadr-availability-replica-states-transact-sql?view=sql-server-ver16)
- [sys.dm_hadr_database_replica_states](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-hadr-database-replica-states-transact-sql?view=sql-server-ver16)
- [sys.availability_replicas](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-availability-replicas-transact-sql?view=sql-server-ver16)
- [sys.availability_groups](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-availability-groups-transact-sql?view=sql-server-ver16)
- [sys.dm_hadr_cluster](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-hadr-cluster-transact-sql?view=sql-server-ver16)

正式开发时对每个 DMV、SQL 版本和权限组合建立能力测试，不能仅依赖一份通用授权清单。
