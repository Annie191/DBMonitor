# SQL Server 监控负载验证工具

此工具独立于只读 Agent，必须由操作人员显式执行。它使用当前 Windows 域身份，在指定节点创建全新的专用测试数据库；同名数据库存在时拒绝运行。不要把它设置为周期任务。

构建：

```powershell
dotnet publish tools/DBMonitor.LoadTest -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/loadtest-win-x64
```

配置不含密码，字段名称区分大小写：

```json
{
  "Server": "sql01.example.local",
  "ExpectedServer": "SQL01",
  "Database": "DBMonitor_LoadTest_20261025_120000",
  "OutputDirectory": "C:\\ProgramData\\DBMonitor-Lab\\run-20261025-120000"
}
```

`Server` 指定节点 DNS，`ExpectedServer` 必须与 `SERVERPROPERTY('ServerName')` 一致。数据库名称必须符合 `DBMonitor_LoadTest_YYYYMMDD_HHMMSS`，输出目录必须使用绝对路径、仅允许测试身份和管理员访问。连接要求加密；此试点工具明确允许测试 SQL 自签名证书，不适合作为生产连接模板。

在具备创建数据库权限的完整域登录进程中执行：

```powershell
.\DBMonitor.LoadTest.exe --run C:\ProgramData\DBMonitor-Lab\run.json
```

远程使用 WinRM 时，其网络登录可能无法向 SQL 传递身份。此次测试通过加密 PSRP 传入凭据，使用临时 Windows 计划任务建立完整域登录；任务另外限制执行时间为 16 分钟，完成后移除。不要在命令行、配置文件或脚本中写入域密码。

## 阶段和限制

| 阶段 | 计划持续 | 操作 |
|---|---:|---|
| baseline | 120 秒 | 无业务负载，记录基线 |
| prepare | 通常数秒 | 新建库、Customers / Events / LockProbe 三张表、客户和事件索引 |
| bulk_insert | 180 秒 | 两路批量写入，每批 2,000 行，批间隔至少 750 ms |
| aggregation | 150 秒 | 两路扫描、连接和按区域聚合，读取 Payload 校验值 |
| mixed | 150 秒 | 一路批量写入、一路扫描聚合、一路索引查询和小批更新 |
| blocking | 约 85 秒 | 持有 LockProbe 单行事务 80 秒，使另一会话等待；随后回滚并释放 |
| cooldown | 120 秒 | 关闭负载连接，等待指标恢复 |

- 最多 150 万行 Events，另有 10,000 行 Customers 和 1 行 LockProbe。
- 新库使用 SIMPLE 恢复模式；数据最多 1,536 MiB、日志最多 512 MiB，初始各 128 MiB。关闭新测试库的 Query Store，避免把压测历史长期保留。
- 最多三路正常业务负载连接；健康检查另有短暂连接。扫描和批量插入限制 `MAXDOP 1`；没有改变实例级配置。
- 普通 SQL 超时 20 秒、锁等待 5 秒；创建库超时 60 秒；专用阻塞验证另设 85 秒锁等待与 90 秒命令超时。
- 全过程最多 15 分钟，每 15 秒检查内存、磁盘、节点角色和 `STOP` 文件。可用物理内存少于 2 GiB、任一已有数据库文件卷余量少于 10 GiB，或节点不再为 PRIMARY 时停止。
- `run.lock` 以排他创建方式防止复用输出目录；每次测试必须更换库名和输出目录。
- 不修改现有业务表、不清理实例缓存、不触发 AG 切换。测试库不加入 AG，因此不用于验证日志发送 / redo 压力。

## 停止与证据

在运行输出目录创建名为 `STOP` 的空文件，将在下一次检查时取消负载。若使用此次临时任务，也可以运行 `Stop-ScheduledTask -TaskName DBMonitor-LoadTest-run` 停止整个测试进程。关闭连接会回滚未提交事务。

输出 `events.jsonl` 包含 UTC 阶段时间、进度和最终 SQL 核验；`result.json` 包含成功状态、完成数量和错误。阶段结束时取消正在运行的命令，提交数与客户端确认数有极小概率差异，应以最后的实际 `COUNT_BIG(*)` 为准。

测试结束后保留新建库供检查，不自动删库。需要清理时，由 DBA 确认名称和 `DBMonitor.LoadTest` 数据库扩展属性后再删除这个专用数据库。

本次实际测试结果见 负载验证报告（内部归档，未随源码公开）。
