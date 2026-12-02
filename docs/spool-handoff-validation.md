# Agent Spool与Receiver衔接修复（2026-12-03）

代码修复提交：31cc616058e71c169f7b377358d168fdbeecef82。此次补齐的是客户端历史队列到Receiver之间的路径；上一轮HTTP直接提交混合批次，以及旧Runner更新配置后的新采样，都不能证明旧混合Spool能到达Receiver。

## 旧二进制的实际限制

本轮在冻结旧Runner的数据目录预写原始SQL Server + MySQL混合Spool，随后让真实Receiver下发仅SQL Server配置，再运行原始重放流程，确认：旧Runner删除了混合文件，Receiver没有收到该BatchId。另一对照确认：目标降为空时，旧Runner保留队列却不上传。两个结果都是明确的失败对照，不能解释为“旧版已支持无损混合重放”。

旧二进制不会因修改当前源码而改变。本轮提供的支持路径是：停止Agent、备份原目录、先用新版Agent把历史交给Receiver并收到持久化ACK，再启动旧二进制。未经准备直接回退到原始旧Runner仍有数据丢失风险。

## 当前Agent的改动

- Assignment中缺少部分目标不再触发obsolete_batch_removed整批删除。有效保留期及容量内的原始队列字节和BatchId交给Receiver处理，不在客户端重写混合载荷。
- Assignment启用但Targets为空时，仍进入历史重放；不连接数据库，也不生成空live批次。
- Receiver对不再支持但仍绑定的目标做能力过滤，保留合法SQL Server部分；Agent仅在收到匹配BatchId/Mode的持久化ACK后删除该文件。HTTP拒绝、超时和错误ACK保留队列。
- 正常采集的既有24小时/容量策略保持；专门的回退准备模式不执行这两项清理，避免在回退过程中静默删除待处理历史。

## 回退准备命令

保持Receiver运行，先停止Agent服务/控制台进程并备份完整数据目录。使用包含本次修复的新版程序及原配置：

```powershell
& '新版Agent目录\DBMonitor.Agent.exe' --config '原agent.json绝对路径' --prepare-sqlserver-rollback
# 源码构建也可使用 dotnet DBMonitor.Agent.dll，参数相同。
```

此模式只声明sqlserver能力，要求成功取得当前SQL Server Assignment；不采集数据库或创建新批次，只提交既有队列。每次最多10批、5秒上传预算，需要时重复调用。

| 退出码 | 含义与后续动作 |
|---|---|
| 0 | 新配置已确认、队列已排空且ACK匹配；保持Agent停止，再替换旧二进制 |
| 2 | 尚有历史、断网/拒绝、配置仍含MySQL或许可暂停；保留目录、解决问题后重试，不应启动旧Runner |
| 1 | 配置/启动失败，包括队列锁冲突；先解决错误，保持数据目录 |

仅有缓存、未取得新配置时，即使队列为空也不会返回准备成功。离线无法完成这一前置步骤；不要仅移走assignment.json就把混合Spool交给旧二进制，也不要清空身份、凭据、许可或Spool。超过服务端接收时限或真实解除绑定导致拒绝的批次会保留，需人工核对/归档，不修改时间戳或身份绕过校验。

## 跨组件及构建验证

ReceiverChecks共54项通过，包含：

1. 原始旧Runner的混合文件删除、零目标队列饥饿两个真实对照。
2. 当前Agent在本地预写混合Spool后拉取SQL Server配置并重放，Receiver确实在原始批次存储中保存原BatchId且仅含SQL Server，观测时间与查询数据保持；本地文件在ACK后移除。
3. 启动实际Agent命令行，经证书固定的HTTPS执行回退准备。Receiver按原历史ID持久化SQL Server部分，未出现新采样批次；之后在同一目录启动冻结旧Runner仍能正常上报。
4. 零目标当前Agent重放旧MySQL批次并收到不含目标数据的持久化回执，没有伪造新的空live批次。
5. 目标不在绑定范围或端点与当前绑定不符而导致403时，原字节和文件保留，准备模式报告未完成。
6. target_engine_filtered最终SQLite诊断载荷同时含sourceCollector和databaseType=mysql，实际验证白名单没有丢字段。

AgentChecks共43项通过，新增覆盖排空的10批上限、原ID顺序、剩余队列与后续排空，以及断网、混合配置、错误ACK和许可暂停时不误报成功、不采集新数据、保留原历史。

ReceiverChecks目录变量改为显式DirectoryInfo?。本机使用仓库指定SDK 10.0.402，在Nullable及TreatWarningsAsErrors开启时执行Release构建，并额外传入--warnaserror，实际零警告、零错误；未复现原先var写法的CS8600，未禁用任何警告规则。

LegacyRollbackChecks 28项继续通过，原始Runner与Models未修改。由于当前诊断白名单增加databaseType，旧Harness的Diagnostics改为从6bbf68e按原SHA256冻结，保证旧Runner依赖也保持原始行为；没有通过修改旧源码伪造通过。

## 探针目录保留

check-live成功后删除自身缓存、Spool、日志和诊断队列；失败现场具有归属标记并保留7天，下次运行时清理到期且无活动租约的目录。活动探针、无标记的旧现场、其他名称目录、损坏标记及含链接的内容保留；所有递归删除前检查绝对路径、GUID目录名、归属和链接边界。

DemoChecks 7项验证成功清理、失败保留、近期/到期保留、活动租约、不相关目录及损坏标记。真实check-live额外核对成功后没有新增遗留目录，旧版本无标记现场未自动删除。

SQL查询在跨组件HTTP/HTTPS回归中使用夹具，不将这些结果声称为真实SQL Server域环境、Windows服务回退或历史安装介质验收。真实数据库测试仍限本机MySQL 8.4.7。

## 本轮整体部署复测

最终 **943项通过、0项失败**，本轮独立计数，不累加先前各轮结果：

| 范围 | 通过数 |
|---|---:|
| 21套模块回归（含Agent 43、Receiver 54、旧Runner 28、Demo清理7） | 733 |
| 8组浏览器/API/真实复制故障 | 200 |
| check-live真实TLS采集、上报、持久化/重复ACK与失败关闭 | 10 |
| **合计** | **943** |

Agent、Receiver、Portal和Demo工具重新构建并启动，四项Release零警告、零错误；工作区24个Portal资源与实际提供的资源一致，专项故障所记录的DLL SHA256与部署记录一致。新增成功探针目录消失的现场核对独立于上述计数。最后增加SQL历史内容不变断言后，ReceiverChecks单独重跑54项通过，其余本轮模块输出保留。

最新真实复制专项时间为 **2026-12-03 03:27:14至03:30:44（Asia/Shanghai）**：实际停止SQL线程后只触发线程告警、延迟未知；03:27:54.433第一次健康采样保留事件，03:28:09.429第二次采样恢复。随后通过副本演示探针表短时锁定制造66秒、81秒实际延迟，两线程均Yes时仅触发延迟告警，首页和当前检查正确展示。连续UNKNOWN观测未恢复已有延迟事件；03:30:24.494第一次健康采样保留，03:30:39.512第二次采样后恢复。阈值及恢复规则未修改，已查看本轮延迟活动页截图。

最终I/O=Yes、SQL=Yes、延迟0秒、复制错误号0，两条复制告警恢复且锁助手退出。部署前后配置、设备令牌、证书、许可安装密钥、MySQL UUID文件、监控凭据引用及目标/代理绑定保留，历史事件/采样数量未减少。没有在真实Demo目录执行旧Agent回退或回退准备命令；这些跨组件测试全部在独立端口/数据目录完成。

证据在忽略目录.local/spool-handoff-fix：results.json、browser-results.json、summary.json、deployment.json、receiver-nullable-build.log、probe-live-cleanup.json、真实故障JSON、各套日志、状态前后核对及备份；截图位于screenshots。备份、数据库、密钥和运行现场不随Git或源码ZIP发布。

本轮没有重复执行Windows安装/升级/卸载实机、Linux/Docker、真实SQL Server域/gMSA、生产压力或外部通知验收；既有环境限制保持。正式版本、许可安装身份、批次SchemaVersion及ACK字段形状不变。
