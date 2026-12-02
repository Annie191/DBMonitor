# 2026-12-03 Receiver能力边界修复与部署验证

后续补充：[Agent Spool衔接验证](spool-handoff-validation.md)确认未修改旧Runner会在本地删除混合历史；本节的HTTP及旧Runner新采样结果不能用来推断其支持混合Spool重放。回退旧二进制必须执行新版排空准备，详见后续记录。

本轮最终复测 **912项通过，0项失败**：20套模块回归702项、8组浏览器/真实故障200项、真实TLS采集与上报链路10项。数量仅来自本轮执行，没有累加[前一轮906项结果](full-validation-2026-12-03.md)。

## 审查项核对

| 审查项 | 当前处理 |
|---|---|
| 能力变化让旧Agent刷新缓存 | 已有40d1271实现：首次确认或集合真正变化才递增Revision，等价心跳不递增；本轮重新验证真正旧Runner |
| 接收Batch时核对能力 | 本轮8c07f69补齐：读取同一控制库快照中的绑定与已保存能力；缺失记录按SQL Server，Batch Header不提升能力 |
| 混合批次的SQL Server保留 | 过滤仍绑定但不支持的目标，仅持久化合格子集，保留原BatchId及持久化/重复ACK；非法绑定、端点或受支持目标类型仍403 |
| 审批最终完整绑定集合 | 已有c3b3db9实现；EngineCapabilityChecks 40项及EnrollmentChecks 40项重新通过，包含已有来源回退后的审批拒绝与事务保留 |
| MySQL提交DatabaseEventBatch | 本轮明确拒绝；SQL Server事件还要求当前sqlserver能力、启用绑定和instance类型，合法事件及重复ACK继续通过 |
| 首页旧Server提示 | 已有6823190实现，renderCard与checkNotice共用coverageStatus；旧Server缺activeChecks的首页/当前检查回归20项重新通过 |

## Receiver HTTP回归：41项

新增DBMonitor.ReceiverChecks启动独立的真实Receiver进程，使用临时控制库、采样库、令牌和本机127.0.0.1随机端口。SQL执行是夹具，不连接SQL Server或任何外部数据库。

先用修复前已部署的Receiver DLL启动独立测试进程，实际复现“能力回退后混合批次仍持久化MySQL”的失败；修复后的同一回归通过。旧二进制没有替换或回退运行中的Demo组件。

检查包括：

- 双引擎缓存后，不带Header的真实配置请求使Revision仅增加一次，目标降为SQL Server；重复请求不再递增。
- 让未修改的历史AgentRunner（原始Revision比较逻辑）直接连接真实Receiver完成HTTP配置拉取、缓存替换、采集分发及持久化ACK；确认缓存、实际采集和上传都仅含SQL Server。
- 能力回退后，即使Batch Header声称双引擎，原始持久化批次、候选来源和历史也不接纳新的MySQL目标；合法SQL Server仍进入选源和历史，SourceCollectorId由认证身份覆盖。
- 旧采集器将缓存中的MySQL误标为SQL Server时，仅丢弃该不支持的已绑定目标，同批SQL Server正常保存。
- 全部目标被过滤时只保存空回执并ACK，保留既有SQL Server选源；重试为Duplicate，能力恢复后不能借同一BatchId重新导入已丢弃数据，新BatchId则正常接纳。
- 能力过滤有明确target_engine_filtered诊断；未绑定目标、错误端点和受支持目标伪造类型仍403且不写回执。
- 已声明双引擎的Agent向MySQL目标提交有效DatabaseEventBatch也返回403，事件及回执均不落库；SQL Server实例事件成功且重复ACK正确，缺少sqlserver能力或Listener身份时拒绝。

历史Harness仅增加可选真实loopback HTTP传输；冻结的Legacy/AgentRunner.cs、Legacy/Models.cs及原始依赖哈希继续由LegacyRollbackChecks验证，28项通过。它没有引用新版Agent来模拟旧比较逻辑，也不代表旧发行安装包或真实Windows服务回退已验收。

## 整体部署与本轮结果

部署Receiver修复提交8c07f695faa0faa16e51419bed7f47f6c51bd99b，重新构建并启动Agent、Receiver、Portal和MySqlDemo，四项目Release均零警告、零错误；保留MySQL数据目录。实际提供的24个Portal静态文件与工作区一致；故障记录中的三个组件DLL哈希与部署记录一致。

首次check-live碰到原测试工具与后台Agent共用agent-data/.cycle.lock的竞争。已让一次性探针使用独立缓存/Spool及日志目录，保持真实设备令牌、本机凭据和TLS设置，后台Agent的生产队列锁逻辑不变。重新构建工具零警告、零错误，随后真实链路10项全部通过；初次失败日志独立保留。

| 本轮测试 | 通过数 |
|---|---:|
| 前述19套模块程序重新执行 | 661 |
| 新增ReceiverChecks | 41 |
| 能力API/浏览器 | 28 |
| Portal双引擎与复制展示 | 34 |
| UNKNOWN展示 | 21 |
| 活动清单与旧Server首页覆盖 | 20 |
| 编辑表单与版本范围 | 16 |
| 已部署全模块页面/读取API | 48 |
| 基础实机浏览器及线程故障恢复 | 13 |
| 专项真实复制故障 | 20 |
| TLS/ACK真实链路 | 10 |
| **合计** | **912** |

模块程序包含权限、Agent、告警、备份、容量、删除、上下文、诊断、能力、审批、多代理、历史、分层采集、旧Runner、许可/签发、邮件、MySQL及Overview，详细名称/计数保存在本轮results.json。PowerShell、Portal JavaScript、测试Python语法及Git空白检查通过。本轮没有重复执行上一轮的Windows升级/卸载隔离35项，也不将其计入912。

## 最新真实故障证据

时间：2026-12-03 **02:33:45至02:37:14（Asia/Shanghai）**；现有Windows MySQL Community 8.4.7主从，固定localhost:23306/23307及演示探针表。

- 实际STOP REPLICA SQL_THREAD后，仅线程告警触发，延迟详情为未知；连续停止观测没有误触发延迟告警。
- 线程恢复：02:34:24.659第一次健康采样保留告警，02:34:39.657第二次独立健康采样后恢复。
- 实际短时锁住副本探针表并在主库提交一次探针增量，线程均Yes，观测到66秒、81秒延迟，超过原60秒阈值的两个采样仅触发延迟告警；首页及当前检查显示服务端事件。
- 释放锁后再次停止SQL线程，连续两次UNKNOWN没有恢复已有延迟告警。
- 延迟恢复：02:36:54.711第一次健康采样保留告警，02:37:09.725第二次独立健康采样后恢复。
- 最终I/O=Yes、SQL=Yes、延迟0秒、复制错误号均0，两条告警恢复且当前检查移除；锁进程正常退出，SQL线程已启动。实际查看本轮延迟活动页截图。

部署前后配置、设备令牌、证书、许可安装密钥、MySQL UUID文件及监控凭据引用哈希一致；目标/代理及绑定不变，历史事件/采样数量未减少。审计、配置Revision和登录记录可因正常验证操作增长。没有改变60秒阈值、两次恢复要求、正式版本或历史事件。

## 证据和边界

本地忽略目录`.local/receiver-boundary-fix/`保存results.json、browser-results.json、summary.json、deployment.json、每套日志、修复前失败、首次探针锁冲突、状态前后核对/备份及真实故障JSON；截图另存于该目录screenshots，后续测试不会覆盖本轮副本。数据库、身份、私钥和原始运行记录仅留本机，不随Git或源码ZIP发布。

真实HTTP旧Agent回归使用模拟SQL查询；真实数据库故障仅在MySQL 8.4.7上执行。SQL Server域/gMSA、Windows服务安装/回退、Linux/Docker运行、其他MySQL版本和生产压力仍未验收；外部邮件/短信未发送。本轮没有重跑Linux专用测试，前一轮24项因缺少Linux环境跳过的限制保持不变。
