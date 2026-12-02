'use strict';
const $ = id => document.getElementById(id);
const esc = value => String(value ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const fmt = (value, decimals = 0) => value == null || !Number.isFinite(Number(value)) ? '—' : Number(value).toLocaleString('zh-CN',{maximumFractionDigits:decimals});
const date = value => value ? new Date(value).toLocaleString('zh-CN',{timeZone:'Asia/Shanghai',hour12:false}) : '尚未收到';
const clock = value => new Date(value).toLocaleTimeString('zh-CN',{timeZone:'Asia/Shanghai',hour12:false,hour:'2-digit',minute:'2-digit'});
const state = {page:'overview',engine:'all',data:null,target:'example-sql-01',hours:1,history:null,csrf:null,error:null,busy:false,search:'',permissions:[],targetPermissions:{},userId:null};
let historyRequest=null;
const hasPermission=(permission,target)=>target?state.targetPermissions?.[target]?.includes(permission)===true:state.permissions.includes(permission);
function pageAllowed(page){return page==='account'||(['overview','inventory','backups','topology','performance','alerts','collectors'].includes(page)?hasPermission('monitor.read'):page==='alertHistory'?['alerts.read','alerts.rules.manage','notifications.manage'].some(p=>hasPermission(p)):page==='notifications'?hasPermission('notifications.manage'):page==='management'?hasPermission('agents.read')||hasPermission('monitor.manage'):page==='diagnostics'?hasPermission('diagnostics.platform.read')||hasPermission('diagnostics.target.read'):page==='access'?hasPermission('access.read')||hasPermission('audit.read'):false);}
const navGroup=page=>['alerts','notifications','alertHistory'].includes(page)?'alertHistory':['collectors','diagnostics','management'].includes(page)?'management':page==='backups'?'inventory':page;
function defaultPage(group){return (group==='management'?['management','collectors','diagnostics']:group==='alertHistory'?['alertHistory','alerts','notifications']:[group]).find(pageAllowed);}
function sectionNavigation(){
 const group=navGroup(state.page);let items=[];
 if(group==='inventory')items=[['inventory','实例与数据库'],['backups','备份监控']].filter(([page])=>pageAllowed(page)).map(([page,name])=>`<button data-page="${page}" class="${state.page===page?'selected':''}">${name}</button>`);
 if(group==='management')items=[['management','接入管理'],['collectors','采集状态'],['diagnostics','诊断日志']].filter(([page])=>pageAllowed(page)).map(([page,name])=>`<button data-page="${page}" class="${state.page===page?'selected':''}">${name}</button>`);
 if(group==='alertHistory')items=[['history','告警记录','alerts.read'],['rules','告警规则','alerts.rules.manage'],['deliveries','通知记录','notifications.manage']].filter(([, ,permission])=>hasPermission(permission)).map(([tab,name])=>`<button data-page="alertHistory" data-alert-section="${tab}" class="${state.page==='alertHistory'&&AlertUI.tab===tab?'selected':''}">${name}</button>`).concat([['notifications','通知配置'],['alerts','当前检查']].filter(([page])=>pageAllowed(page)).map(([page,name])=>`<button data-page="${page}" class="${state.page===page?'selected':''}">${name}</button>`));
 $('sectionTabs').innerHTML=items.length?`<div class="section-tabs">${items.join('')}</div>`:'';
}
const titles = {
 backups:['数据库备份监控','DATABASE BACKUPS','查看备份时效、SQL Server Agent 作业、执行进度及历史结果。'],
 access:['用户与权限','IDENTITY & ACCESS','管理本地账号、角色与环境 / 实例范围，查询安全审计。'],
 account:['我的账号','MY ACCOUNT','修改密码、绑定多因素认证和管理登录会话。'],
 overview:['数据库运行总览','DATABASE FLEET','统一观察可用性，深入查看实例和集群状态。'],
 inventory:['实例与数据库','DATABASE INVENTORY','查看已接入实例、数据库状态与连接身份。'],
 topology:['集群与复制','HIGH AVAILABILITY','按环境浏览可用性组，进入单个 AG 查看拓扑、同步与关联实例告警。'],
 performance:['性能趋势','PERFORMANCE INSIGHTS','按实例分析批处理、连接、内存和磁盘 I/O。'],
 alerts:['状态检查','CURRENT HEALTH CHECKS','根据当前采样识别连接、数据时效和同步异常。'],
 alertHistory:['告警中心','ALERT HISTORY','追踪告警触发、恢复与通知结果，默认查询最近一个月。'],
 notifications:['通知配置','NOTIFICATION CHANNELS','自行配置邮件和短信网关，按级别发送触发与恢复通知。'],
 collectors:['采集状态','COLLECTORS & ADAPTERS','检查采集链路、查询可见范围和数据库接入能力。'],
 management:['接入配置','MONITORING CONFIGURATION','审批新代理接入，添加 SQL Server / MySQL 实例，并安排负责采集的代理。'],
 diagnostics:['诊断日志','DIAGNOSTIC LOGS','定位采集、上报、配置与服务端处理中的故障。']
};
const queryNames = {backup_inventory:'最近成功备份',backup_history:'备份完成记录',backup_jobs:'SQL Agent 备份作业',backup_running:'运行中备份',identity:'实例身份',auth:'连接认证',instances:'实例资源',databases:'数据库状态',ag_replicas:'AG 副本',ag_databases:'AG 数据库',listeners:'Listener',blocking:'活动请求 / 阻塞',file_io_counters:'文件 I/O',performance_counters:'性能计数器',io_pending:'待完成 I/O',session_context:'会话与 SQL 上下文',deadlock_reports:'死锁事件明细',volume_capacity:'磁盘容量'};
Object.assign(queryNames,{mysql_status:'状态计数',mysql_variables:'实例参数',mysql_replication:'经典复制',mysql_databases:'数据库清单'});
const metrics = {qps:['MySQL QPS','queries/s','#148d80'],threadsRunning:['MySQL 活动线程','个','#548ccc'],batchRate:['批处理速率','batch/s','#148d80'],connections:['用户连接数','个','#548ccc'],memoryMiB:['SQL 进程内存','MiB','#7d83b8'],ioMiB:['磁盘 I/O 吞吐','MiB/s','#ba9051'],readLatency:['文件读延迟','ms','#478fc2'],writeLatency:['文件写延迟','ms','#d08b59'],deadlocks:['区间死锁次数','次/采样区间','#c46978'],pendingIoMs:['最长未完成 I/O','ms','#8876b9'],diskFreePercent:['最低磁盘剩余比例','%','#b5754b']};
const badge = (text,type='ok') => `<span class="status ${type}"><span class="dot"></span>${esc(text)}</span>`;
const usableQuery = (target,q) => {if(q?.status!=='ok')return false;if(!q.observedAt)return true;const profile=target.sampling??{},interval=['auth','listeners'].includes(q.name)?(profile.inventorySeconds??300):['databases','volume_capacity','deadlock_reports'].includes(q.name)?(profile.stateSeconds??60):(profile.performanceSeconds??15),age=(new Date(target.observedAt)-new Date(q.observedAt))/1000;return age>=-30&&age<=Math.max(45,interval*2);};
const rows = (target,name) => target?.queries?.find(q=>q.name===name&&usableQuery(target,q))?.rows ?? [];
const queryOk = (target,name) => target?.queries?.some(q=>q.name===name&&usableQuery(target,q))===true;
const allTargets = () => (state.data?.expectedTargets ?? []).map(expected=>({...expected,...state.data?.batch?.targets?.find(t=>t.id===expected.id)}));
const targets = () => allTargets().filter(t=>state.engine==='all'||(t.databaseType??'sqlserver')===state.engine);
const instances = () => targets().filter(t=>t.kind==='instance');
const localReplica = t => rows(t,'ag_replicas').find(r=>r.is_local===true&&(!t.agGroup||String(r.group_id??r.ag_name)===t.agGroup));
const age = target => target?.observedAt ? (Date.now()-new Date(target.observedAt))/1000 : Infinity;
function health(t) {
 if(state.error)return ['连接中断','unknown'];
 if(!t.observedAt)return ['等待采集','unknown'];
 if(age(t)<-30)return ['时钟偏差','unknown'];
 if(age(t)>180)return ['数据过期','unknown'];
 if(!t.connected)return ['连接失败','bad'];
 if(t.databaseType==='mysql'&&queryOk(t,'mysql_replication')&&MySqlUI.status(t)[1]==='bad')return MySqlUI.status(t);
 if(t.databaseType==='mysql'&&queryOk(t,'mysql_replication')&&MySqlUI.status(t)[1]==='unknown')return MySqlUI.status(t);
 if(t.queries?.some(q=>q.status!=='ok'))return ['部分采集失败','warn'];
 const replicas=rows(t,'ag_replicas').filter(r=>r.is_local===true);
 if(replicas.some(replica=>replica.synchronization_health_desc!=='HEALTHY'||replica.connected_state_desc!=='CONNECTED'))return ['同步需关注','warn'];
 if(rows(t,'ag_databases').some(r=>r.is_local && (r.is_suspended || r.synchronization_health_desc!=='HEALTHY')))return ['同步需关注','warn'];
 return ['正常','ok'];
}
function issues() {
 const found=[];
 for(const t of targets()) {
  const add=problem=>found.push({targetId:t.id,...problem});
  const [label,type]=health(t);
  if(type==='unknown'||!t.connected){add({name:t.name,title:label,detail:type==='unknown'?'当前状态无法确定，请检查采集时间和链路。':`数据库连接未成功，错误号 ${t.errorNumber ?? '未知'}。`,type});continue;}
  for(const q of t.queries ?? [])if(q.status!=='ok')add({name:t.name,title:`${queryNames[q.name]??q.name}采集失败`,detail:`状态 ${q.status} · 错误号 ${q.errorNumber ?? '未知'}`,type:'warn'});
  if(t.databaseType==='mysql'&&queryOk(t,'mysql_replication')&&MySqlUI.status(t)[1]==='bad')add({name:t.name,title:'MySQL 复制线程异常',ruleId:'mysql_replication',detail:'复制线程停止或返回错误；延迟观测单独判断，请查看集群与复制。',type:'bad'});
  for(const replica of rows(t,'ag_replicas').filter(r=>r.is_local===true))if(replica.synchronization_health_desc!=='HEALTHY'||replica.connected_state_desc!=='CONNECTED')add({name:t.name,title:'AG 副本状态异常',detail:`${replica.ag_name??'未知 AG'} · ${replica.synchronization_health_desc ?? '未知'} / ${replica.connected_state_desc ?? '未知'}`,type:'bad'});
  for(const r of rows(t,'ag_databases').filter(r=>r.is_local&&(r.is_suspended||r.synchronization_health_desc!=='HEALTHY')))add({name:t.name,title:`${r.database_name} 同步需关注`,detail:`${r.synchronization_state_desc ?? '未知'}${r.is_suspended?' · 已挂起':''}`,type:'warn'});
  const blocking=rows(t,'blocking').filter(r=>Number(r.blocking_session_id)>0);
  if(blocking.length)add({name:t.name,title:`${blocking.length} 个请求正在等待阻塞解除`,detail:'当前采样观察到阻塞，查看性能页中的活动请求。',type:'warn'});
 }
 for(const incident of AttentionUI.activeChecks()){
  const target=targets().find(t=>t.id===incident.target_id&&t.databaseType==='mysql');
  if(!target||!['mysql_replication','mysql_replication_lag'].includes(incident.rule_id))continue;
  const index=found.findIndex(problem=>problem.targetId===target.id&&problem.ruleId===incident.rule_id);
  const problem={targetId:target.id,name:target.name,title:incident.title,ruleId:incident.rule_id,incidentId:incident.id,type:incident.severity==='critical'?'bad':'warn',detail:`服务端未恢复告警 · 触发于 ${date(incident.triggered_at)}；查看告警中心了解详情。`};
  if(index>=0)found[index]=problem;else found.push(problem);
 }
 return found;
}
const kpi = (label,value,note,style='') => `<div class="card kpi"><div class="kpi-label">${esc(label)}</div><div class="kpi-value ${style}">${value}</div><div class="kpi-note">${esc(note)}</div></div>`;
const table = (heads,body) => `<div class="table-wrap"><table><thead><tr>${heads.map(h=>`<th>${esc(h)}</th>`).join('')}</tr></thead><tbody>${body || `<tr><td colspan="${heads.length}" class="empty">暂无可用数据</td></tr>`}</tbody></table></div>`;
const card = (title,body,aside='') => `<section class="card wide"><div class="card-head"><h2>${title}</h2>${aside}</div>${body}</section>`;
function engineCards() {
 return `<div class="engine-cards">${['sqlserver','mysql','oracle'].map(engine=>{const items=allTargets().filter(t=>t.kind==='instance'&&(t.databaseType??'sqlserver')===engine);return `<button class="card engine-card" data-engine="${engine}"><div class="engine-title">${esc(engine==='sqlserver'?'SQL Server':engine==='mysql'?'MySQL':'Oracle')}</div><div class="engine-number">${engine==='oracle'?'规划中':items.length}</div><div class="engine-caption">${items.filter(t=>health(t)[1]==='ok').length} / ${items.length}</div></button>`;}).join('')}</div>`;
}
function targetTable() {
 return table(['实例 / 入口','采集状态','角色 / 落点','数据库','认证 / 加密','最近采集'],targets().filter(t=>`${t.name} ${t.endpoint}`.toLowerCase().includes(state.search.toLowerCase())).map(t=>{
  if(t.databaseType==='mysql')return `<tr><td><button class="instance-link" data-target="${esc(t.id)}">${esc(t.name)}</button><span class="subtext">MySQL · ${esc(t.endpoint)}</span></td><td>${badge(...health(t))}</td><td>${badge(...MySqlUI.status(t))}</td><td>${queryOk(t,'mysql_databases')?rows(t,'mysql_databases').length:'—'}</td><td>MySQL · TLS VerifyFull</td><td>${esc(date(t.observedAt))}</td></tr>`;
  const identity=rows(t,'identity')[0], auth=rows(t,'auth')[0], replica=localReplica(t);
  const role=t.kind==='listener'?(identity?.server_name??'未知'):replica?.role_desc==='PRIMARY'?'主副本':replica?.role_desc==='SECONDARY'?'辅助副本':replica?.role_desc??'—';
  return `<tr><td><button class="instance-link" data-target="${esc(t.id)}">${esc(t.name)}</button><span class="subtext mono">${esc(t.endpoint)}</span><span class="subtext">${esc(t.environment??'')} · 来源 ${esc(t.sourceCollectorId??state.data?.collectorId??'—')}</span></td><td>${badge(...health(t))}</td><td>${esc(role)}<span class="subtext">${t.kind==='listener'?'应用连接入口':esc(replica?.ag_name??'SQL 实例')}</span></td><td>${t.kind==='listener'?'—':t.connected&&queryOk(t,'databases')?fmt(rows(t,'databases').length):'—'}</td><td>${esc(auth?.auth_scheme??'—')}<span class="subtext">${auth?`加密 ${esc(auth.encrypt_option)}`:'未取得连接信息'}</span></td><td>${t.observedAt?esc(clock(t.observedAt)):'—'}<span class="subtext">${Number.isFinite(age(t))?`${fmt(Math.max(0,age(t)))} 秒前`:'等待采集'}</span></td></tr>`;
 }).join(''));
}
function historyControls() {
 return `<div class="controls"><select id="targetSelect" aria-label="选择实例">${instances().map(t=>`<option value="${esc(t.id)}" ${t.id===state.target?'selected':''}>${esc(t.name)}</option>`).join('')}</select><select id="rangeSelect" aria-label="时间范围">${[1,4,24].map(h=>`<option value="${h}" ${state.hours===h?'selected':''}>最近 ${h} 小时</option>`).join('')}</select></div>`;
}
function chart(metric,small=false) {
 const [name,unit,color]=metrics[metric],history=state.history;
 if(!history||history.targetId!==state.target||history.hours!==state.hours)return `<div class="chart-loading">正在读取${esc(name)}…</div>`;
 const points=history.points??[],valid=points.filter(p=>p[metric]!=null && Number.isFinite(Number(p[metric])));
 if(!valid.length)return `<div class="chart-empty"><strong>暂无可计算的${esc(name)}</strong><span>需要连续有效采样；无 I/O 操作时延迟不计。</span></div>`;
 const width=640,height=small?165:195,left=47,right=12,top=18,bottom=29,minT=new Date(points[0].time).getTime(),maxT=Math.max(minT+1000,new Date(points.at(-1).time).getTime());
 const max=Math.max(1,...valid.map(p=>Number(p[metric])))*1.16;
 const x=p=>left+(new Date(p.time)-minT)/(maxT-minT)*(width-left-right),y=p=>height-bottom-Number(p[metric])/max*(height-top-bottom);
 let path='',pen=false,priorTime=null;
 for(const p of points){if(p[metric]==null||!Number.isFinite(Number(p[metric]))){pen=false;continue;}const t=new Date(p.time).getTime();if(priorTime!=null && t-priorTime>180000)pen=false;path+=`${pen?'L':'M'}${x(p).toFixed(1)},${y(p).toFixed(1)} `;pen=true;priorTime=t;}
 const grid=[0,.5,1].map(v=>{const y0=height-bottom-v*(height-top-bottom);return `<line x1="${left}" y1="${y0}" x2="${width-right}" y2="${y0}" stroke="#e9eef3" stroke-dasharray="3 4"/><text x="${left-9}" y="${y0+4}" text-anchor="end" fill="#91a0ad" font-size="10">${esc(fmt(max*v,max<10?2:0))}</text>`;}).join('');
 const last=valid.at(-1);
 return `<div class="chart" aria-live="off"><svg data-chart-metric="${metric}" data-chart-bounds="${left} ${top} ${width-right} ${height-bottom}" data-chart-range="${minT} ${maxT}" data-chart-max="${max}" viewBox="0 0 ${width} ${height}" role="img" tabindex="0" aria-describedby="chartHelp" aria-label="${esc(name)}历史曲线，${points.length} 个采样点，单位 ${esc(unit)}">${grid}<path d="${path}" fill="none" stroke="${color}" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"/><circle cx="${x(last)}" cy="${y(last)}" r="3.2" fill="${color}"/><g class="chart-cursor" visibility="hidden" aria-hidden="true"><line y1="${top}" y2="${height-bottom}" stroke="#7893a6" stroke-dasharray="4 4"/><circle r="4.5" fill="${color}" stroke="#fff" stroke-width="2"/></g><text x="${left}" y="${height-7}" fill="#91a0ad" font-size="10">${esc(clock(points[0].time))}</text><text x="${width-right}" y="${height-7}" text-anchor="end" fill="#91a0ad" font-size="10">${esc(clock(points.at(-1).time))}</text></svg></div><div class="chart-footer"><span>${points.length} 个实际采样 · ${esc(unit)}</span><span>悬停或轻触查看数值 · 空档为数据不可用</span></div>`;
}
function selectedHistory() {return state.history?.targetId===state.target&&state.history.hours===state.hours?state.history:null;}
function lastValue(metric) {
 const last=selectedHistory()?.points?.at(-1),age=last?Date.now()-new Date(last.time):Infinity;
 return !state.error && last?.connected!==false && age>=-30000 && age<180000 ? fmt(last?.[metric],metric==='connections'||metric==='deadlocks'?0:2) : '—';
}
function performanceCard(metric) {
 if(!['deadlocks','pendingIoMs'].includes(metric))return `<section class="card"><div class="card-head"><h2>${esc(metrics[metric][0])}</h2><div class="chart-value">${lastValue(metric)} <small>${esc(metrics[metric][1])}</small></div></div>${chart(metric)}</section>`;
 const deadlocks=metric==='deadlocks',title=deadlocks?'时段累计死锁次数':'时段最长未完成 I/O 峰值',unit=deadlocks?'次':'ms';
 const history=selectedHistory(),summary=history?.summary?.[metric],latest=lastValue(metric),hasValue=summary?.value!=null;
 const stale=history&&(state.error||Date.now()-new Date(history.generatedAt)>180000);
 const status=!history?'正在读取所选时段…':!summary?'时段统计暂不可用':!hasValue?'无有效数据':summary.partial?`${deadlocks?'已知累计':'已观测峰值'} · 统计不完整`:deadlocks?'按有效区间累计':'按有效采样取峰值';
 const detail=hasValue?(deadlocks?`有效区间：${date(summary.from)} → ${date(summary.to)} · 覆盖 ${fmt(summary.coverageSeconds/60,1)} 分钟`:`峰值首次采样：${date(summary.peakAt)} · ${fmt(summary.validCount)} 个有效采样`):'缺失数据不会计为 0。';
 const note=deadlocks?'曲线仍显示每个采样区间的次数；跨越时段起点的区间不计入累计。累计次数不等于告警条数。':'峰值是采样到的最长未完成 I/O 时长，可能漏过采样间隙内的峰值；不等于磁盘已发生超时。';
 return `<section class="card period-card" data-period-metric="${metric}"><div class="card-head"><h2>${title}</h2><div class="chart-value period-value">${fmt(summary?.value,deadlocks?0:2)} <small>${unit}</small></div></div><div class="period-meta"><span>最近 ${state.hours} 小时</span><span class="period-status ${summary?.partial?'incomplete':''}">${esc(status)}</span></div><div class="period-latest">${deadlocks?'最新区间':'最新采样'}：<strong>${latest} ${esc(metrics[metric][1])}</strong>${latest==='—'?' · 暂无新鲜有效值':''}${stale?' · 当前保留上次统计':''}</div><div class="period-detail">${esc(detail)}</div>${chart(metric)}<p class="period-note">${note}</p></section>`;
}
function overview() {
 const list=instances(),problems=issues(),clusters=ClusterUI.build();
 return engineCards()+`<div class="kpis">${kpi('DB 实例正常',`${list.filter(t=>health(t)[1]==='ok').length}<small> / ${list.length}</small>`,'包括主副本与辅助副本','teal')}${kpi('高可用集群',clusters.groups.length,clusters.unidentified.length?'另有实例待确认 AG 归属':'按环境 + AG 唯一标识汇总')}${kpi('当前检查问题',problems.length,'当前采样与服务端未恢复告警',problems.length?'orange':'')}${kpi('最近接收',state.data?.receivedAt?clock(state.data.receivedAt):'—','Agent → HTTPS → Receiver')}</div>`+
 `<div class="grid-main">${AttentionUI.render()}${ClusterUI.compact()}</div>`+
 card('实例与连接入口',targetTable(),'<button class="link-button" data-page="inventory">查看数据库 →</button>');
}
function inventory() {
 const t=instances().find(t=>t.id===state.target)??instances()[0],identity=rows(t,'identity')[0],auth=rows(t,'auth')[0];
 return card('已接入对象',`<div class="filter-row"><span class="small-note">物理实例与 Listener 分别监测</span><input id="search" aria-label="搜索实例" placeholder="搜索名称或地址" value="${esc(state.search)}"></div>${targetTable()}`)+
 card(`${esc(t?.name??'实例')} · 数据库`, `<div class="instance-detail"><div class="info-grid"><div class="info-item"><span>版本 / 版本类型</span>${esc(identity?.product_version??'—')}<small class="subtext">${esc(identity?.edition??'未取得身份')}</small></div><div class="info-item"><span>认证方式</span>${esc(auth?.auth_scheme??'—')}<small class="subtext">连接加密 ${esc(auth?.encrypt_option??'未知')}</small></div><div class="info-item"><span>实例状态</span>${t?badge(...health(t)):'—'}<small class="subtext">${esc(date(t?.observedAt))}</small></div></div></div>`+
 table(['数据库','状态','恢复模式','访问','Query Store'],rows(t,'databases').map(r=>`<tr><td><strong>${esc(r.name)}</strong><span class="subtext">ID ${esc(r.database_id)}</span></td><td>${badge(r.state_desc,r.state_desc==='ONLINE'?'ok':'warn')}</td><td>${esc(r.recovery_model_desc)}</td><td>${r.is_read_only?'只读':'可写'}</td><td>${r.is_query_store_on?'已启用':'未启用'}</td></tr>`).join('')),'<span class="small-note">点击上方实例可切换</span>');
}
function performance() {
 const t=instances().find(t=>t.id===state.target),requests=rows(t,'blocking');
 return `<div class="card wide"><div class="card-head"><div class="instance-title"><span class="engine-tag">SQL Server</span><h2>${esc(t?.name??'选择实例')}</h2></div>${historyControls()}</div><div class="data-note">速率按相邻采样差值计算；SQL 重启、计数器归零或间隔超过 180 秒时不连线。磁盘无操作时延迟显示为空。</div></div>`+
 `<div class="grid-equal">${Object.keys(metrics).filter(k=>!['qps','threadsRunning'].includes(k)).map(performanceCard).join('')}</div>`+
 capacityTable(t)+card('当前活动用户请求',table(['会话','数据库 ID','状态','阻塞会话','等待类型','等待 / 已执行','CPU / 逻辑读'],requests.map(r=>`<tr><td>${esc(r.session_id)}</td><td>${esc(r.database_id)}</td><td>${esc(r.status)}</td><td>${r.blocking_session_id?badge(r.blocking_session_id,'warn'):'—'}</td><td>${esc(r.wait_type??'—')}</td><td>${fmt(r.wait_time)} / ${fmt(r.total_elapsed_time)} ms</td><td>${fmt(r.cpu_time)} ms / ${fmt(r.logical_reads)}</td></tr>`).join(''))+'<div class="data-note">最多返回耗时最长的 50 个活动用户请求；相关 SQL 和客户端上下文可在告警详情查看。</div>');
}
function capacityTable(t) {
 const volumes=rows(t,'volume_capacity');
 const valid=r=>r.volume_mount_point&&r.total_bytes!=null&&Number(r.total_bytes)>0&&r.available_bytes!=null&&Number(r.available_bytes)>=0&&Number(r.available_bytes)<=Number(r.total_bytes);
 return card('SQL 文件所在磁盘容量',table(['磁盘 / 卷','总容量','剩余空间','剩余比例','数据库文件数'],volumes.map(r=>{
  const ok=valid(r),percent=ok?100*Number(r.available_bytes)/Number(r.total_bytes):null;
  return `<tr><td><strong>${esc(r.volume_mount_point||'未提供')}</strong><span class="subtext">${esc(r.logical_volume_name||r.file_system_type||'')}</span></td><td>${ok?fmt(r.total_bytes/1073741824,2)+' GiB':'—'}</td><td>${ok?fmt(r.available_bytes/1073741824,2)+' GiB':'—'}</td><td>${percent===null?'未知':fmt(percent,2)+'%'}</td><td>${fmt(r.database_file_count)}</td></tr>`;
 }).join(''))+'<div class="data-note">显示 SQL 数据、日志及 tempdb 文件所在卷的实际可用空间，按卷去重；不代表数据库文件内部空闲页。趋势取每次采样的最低剩余比例。缺失数据表示未知；容量告警阈值在告警规则中配置。</div>');
}
function problemRows(list) {return list.map(p=>`<div class="event" data-check-rule="${esc(p.ruleId??'')}" data-check-incident="${esc(p.incidentId??'')}"><span class="dot ${p.type}"></span><div><strong>${esc(p.title)}</strong><p>${esc(p.name)} · ${esc(p.detail)}</p></div><span class="tail">${badge(p.type==='bad'?'异常':p.type==='unknown'?'未知':'关注',p.type)}</span></div>`).join('');}
function alerts() {
 const list=issues();
 return `<div class="callout">${esc(AttentionUI.checkNotice())} 告警详情、确认、历史和通知结果请到「告警中心」查看。</div>`+
 `<div class="kpis">${kpi('当前问题',list.length,'包含采样问题和未恢复复制告警')}${kpi('连接异常',targets().filter(t=>t.observedAt&&!t.connected&&age(t)<=180).length,'仅统计新鲜采样')}${kpi('数据状态未知',targets().filter(t=>health(t)[1]==='unknown').length,'过期、缺失或时钟偏差')}${kpi('查询失败',targets().reduce((n,t)=>n+(t.queries??[]).filter(q=>q.status!=='ok').length,0),'基于最近批次')}</div>`+
 card('当前检查结果',list.length?problemRows(list):'<div class="health-message"><div class="health-ring">✓</div><div><h3>当前检查未发现异常</h3><p>采集数据新鲜，实例与同步状态正常。</p></div></div>');
}
function collectors() {
 const list=targets(),batch=state.data?.batch;
 const fresh=list.length>0&&list.every(t=>t.observedAt&&age(t)<=180&&age(t)>=-30);
 const count=engine=>allTargets().filter(t=>(t.databaseType??'sqlserver')===engine).length;
 const queryRows=list.flatMap(t=>{
  const names=t.databaseType==='mysql'?['identity','mysql_status','mysql_variables','mysql_replication','mysql_databases']:(t.queries??[]).map(q=>q.name);
  return names.map(name=>{
   const q=t.queries?.find(q=>q.name===name),usable=q&&usableQuery(t,q)&&age(t)<=180&&age(t)>=-30;
   const status=!q?'尚未采集':q.status!=='ok'?q.status:!usable?'数据过期':q.status;
   return `<tr data-query="${esc(name)}" data-query-target="${esc(t.id)}"><td>${esc(t.name)}<span class="subtext">${t.databaseType==='mysql'?'MySQL':'SQL Server'}</span></td><td>${esc(queryNames[name]??name)}<span class="subtext mono">${esc(name)}</span></td><td>${badge(status,!q?'unknown':q.status!=='ok'?'warn':usable?'ok':'unknown')}</td><td>${esc(q?.errorNumber??'—')}</td><td>${esc(date(q?.observedAt??t.observedAt))}</td></tr>`;
  });
 }).join('');
 return card('Windows 采集器 · SQL Server / MySQL',`<div class="padded"><div class="info-grid"><div class="info-item"><span>采集器</span><strong>${esc(state.data?.collectorId==='@fleet'?'多代理协同':state.data?.collectorId??'—')}</strong><small class="subtext">新版 Windows Agent 支持 SQL Server / MySQL 双引擎</small></div><div class="info-item"><span>数据时效</span>${badge(fresh?'最近采样可用':'等待新鲜采样',fresh?'ok':'unknown')}<small class="subtext">超过 180 秒标记为过期</small></div><div class="info-item"><span>当前范围</span><strong>${list.length} 个目标</strong><small class="subtext">${instances().length} 个实例 + ${list.filter(t=>t.kind==='listener').length} 个入口</small></div></div><div class="split-stat"><span>源采集时间</span><strong>${esc(date(batch?.collectedAt))}</strong></div><div class="split-stat"><span>Receiver 接收时间</span><strong>${esc(date(state.data?.receivedAt))}</strong></div><div class="data-note">采集周期以 Agent 已应用的配置为准，可在接入管理中查看。MySQL 每轮采集下列五组查询；空的复制通道结果表示未配置副本通道。</div></div>`)+
 `<div class="adapter-grid"><section class="card adapter"><h3>SQL Server</h3><p>Windows 集成身份验证；采集实例、数据库、AG、请求与性能计数器。</p>${badge(count('sqlserver')?'已接入':'可接入',count('sqlserver')?'ok':'unknown')}</section><section class="card adapter"><h3>MySQL</h3><p>Agent 本机凭据与 TLS VerifyFull；采集身份、状态、参数、经典复制与数据库清单。</p>${badge(count('mysql')?'已接入 Demo':'Demo 可接入',count('mysql')?'ok':'unknown')}</section><section class="card adapter"><h3>Oracle</h3><p>规划支持，尚未实现采集适配器。</p>${badge('规划中','unknown')}</section></div>`+
 card('采集查询与状态',table(['目标 / 引擎','查询组','状态','错误号','采集时间'],queryRows));
}
function render(force=false) {
 if(!pageAllowed(state.page))state.page=['overview','access','alertHistory','management','account'].find(pageAllowed)??'account';
 if(!state.data&&!AlertUI.owns(state.page)&&!ManagementUI.owns(state.page)&&!AccessUI.owns(state.page))return;
 const chartSelection=ChartUI.capture();
 const focused=document.activeElement?.id,selection=['search','clusterSearch'].includes(focused)?$(focused)?.selectionStart:null;
 const title=state.engine==='mysql'&&state.page==='performance'?['MySQL 性能趋势','MYSQL PERFORMANCE','连接数、活动线程与查询速率。']:state.engine==='mysql'&&state.page==='topology'?['MySQL 集群与复制','MYSQL REPLICATION','查看经典复制通道、线程状态、GTID 和延迟。']:titles[state.page];$('pageTitle').textContent=title[0];$('breadcrumbTitle').textContent=title[0];$('eyebrow').textContent=title[1];$('pageSubtitle').textContent=title[2];
 document.querySelectorAll('.nav [data-page]').forEach(el=>{el.hidden=!defaultPage(el.dataset.page);el.style.display=el.hidden?'none':'';el.classList.toggle('active',el.dataset.page===navGroup(state.page));el.setAttribute('aria-current',el.dataset.page===navGroup(state.page)?'page':'false');});
 sectionNavigation();
 $('lastSample').textContent=`最近采集 ${date(state.data?.batch?.collectedAt)}`;
 $('topClock').textContent=date(new Date());
 const warnings=issues();$('issueCount').textContent=warnings.length?String(warnings.length):'';
 const unknown=targets().some(t=>health(t)[1]==='unknown');$('sideHealth').innerHTML=badge(unknown?'数据状态需检查':'采集数据可用',unknown?'unknown':'ok');
 $('connectionBanner').classList.toggle('hidden',LicenseUI.paused()||!state.error&&!unknown);
 document.querySelector('.live-tag').textContent=LicenseUI.paused()?'历史数据（采集已暂停）':'实时数据';
 if(LicenseUI.paused())$('sideHealth').innerHTML=badge('授权暂停采集','unknown');
 $('connectionBanner').textContent=state.error?'Portal 暂时无法读取最新数据，以下保留上次结果。状态已标记为未知。':unknown?'部分目标尚未收到有效的新鲜采样，请检查采集与接入页面。':'';
 document.querySelector('.scope-bar').classList.toggle('hidden',AlertUI.owns(state.page)||ManagementUI.owns(state.page)||AccessUI.owns(state.page));
 if(state.page==='backups'){if(!force&&BackupUI.hold())return;$('content').innerHTML=BackupUI.render();}
 else if(AccessUI.owns(state.page)){if(!force&&AccessUI.dirty())return;$('content').innerHTML=AccessUI.render(state.page);}
 else if(ManagementUI.owns(state.page)){
  if(!force&&(ManagementUI.dirty()||document.activeElement?.closest('#logFilter'))&&$('content').querySelector('form,.mg-actions'))return;
  $('content').innerHTML=ManagementUI.render(state.page);
  ManagementUI.bind();
 }
 else if(AlertUI.owns(state.page)){
  if(AlertUI.dirty()&&!force&&$('content').querySelector('form'))return;
  // Background refresh updates surrounding status, but leaves a diagnosis being read in place.
  if(DiagnosisUI.keepReading())return;
  const diagnosisReading=DiagnosisUI.captureReading();
  const body=document.querySelector('.incident-body'),scroll=body?.scrollTop,open=[...document.querySelectorAll('.context-event[open]')].map(e=>e.querySelector('summary')?.textContent),focusedDetail=document.activeElement?.closest('.incident-drawer')!==null;
  $('content').innerHTML=AlertUI.render(state.page);
  const replacement=document.querySelector('.incident-body');if(replacement&&scroll!==undefined){document.querySelectorAll('.context-event').forEach(e=>e.open=open.includes(e.querySelector('summary')?.textContent));if(focusedDetail)document.querySelector('.incident-drawer')?.focus({preventScroll:true});replacement.scrollTop=scroll;}
  DiagnosisUI.restoreReading(diagnosisReading);
 }
 else if(state.engine==='mysql'||['inventory','performance'].includes(state.page)&&instances().find(t=>t.id===state.target)?.databaseType==='mysql') $('content').innerHTML=MySqlUI.render();
 else if(state.engine==='oracle') $('content').innerHTML=`<div class="card empty"><div class="empty-icon">◇</div><h2>${state.engine==='oracle'?'Oracle':'MySQL'} 尚未接入</h2><p>当前没有该数据库类型的实际采集数据。</p><p>后续接入后将在这里展示实例、复制与性能信息。</p><button data-engine="sqlserver">查看已接入的 SQL Server →</button></div>`;
 else $('content').innerHTML=({overview,inventory,topology:()=>ClusterUI.render()+MySqlUI.topology(),performance,alerts,collectors}[state.page])();
 ChartUI.bind($('content'),state.history,state.target,state.hours,metrics,chartSelection);
 if(['search','clusterSearch'].includes(focused)&&$(focused)){$(focused).focus();$(focused).setSelectionRange(selection,selection);}
}
async function api(path,body,{signal,timeoutMs=12000}={}) {
 const caller=state.userId;
 const controller=new AbortController(),timeout=setTimeout(()=>controller.abort(),timeoutMs),abort=()=>controller.abort();
 signal?.addEventListener('abort',abort,{once:true});if(signal?.aborted)abort();
 let response;
 try{response=await fetch(path,{method:body?'POST':'GET',credentials:'same-origin',cache:'no-store',signal:controller.signal,headers:body?{'Content-Type':'application/json','X-CSRF-Token':state.csrf??''}:{},body:body?JSON.stringify(body):undefined});}finally{clearTimeout(timeout);signal?.removeEventListener('abort',abort);}
 if(!['/api/session','/api/login'].includes(path)&&caller!==state.userId)throw new Error('登录身份已切换，请重新加载当前页面。');
 if(response.status===401 && path!=='/api/login'){showLogin();throw new Error('登录已过期，请重新登录。');}
 if(!response.ok){const detail=await response.json().catch(()=>null);throw new Error(response.status===429?'尝试过于频繁，请稍后重试。':path==='/api/login'?'账号、密码或验证码不正确，或账号暂时不可用。':response.status===403?'没有执行此操作的权限。':detail?.error??'操作失败，请稍后重试。');}
 return response.status===204 || response.headers.get('content-length')==='0'?null:response.json();
}
async function getSession() {const session=await api('/api/session');state.csrf=session.csrfToken;state.permissions=session.permissions??[];state.targetPermissions=session.targetPermissions??{};state.userId=session.userId;if(AccessUI.activating())return false;if(session.authenticated){$('currentUser').textContent=session.user;showApp();return true;}showLogin();return false;}
function showLogin(){historyRequest?.controller.abort();historyRequest=null;$('appView').classList.add('hidden');$('loginView').classList.remove('hidden');state.data=null;state.history=null;state.permissions=[];state.targetPermissions={};state.userId=null;ChartUI.clear();AlertUI.clear();ManagementUI.clear();ClusterUI.clear();AttentionUI.clear();AccessUI.clear();BackupUI.clear();$('content').innerHTML='';}
function showApp(){$('loginView').classList.add('hidden');$('appView').classList.remove('hidden');}
async function refresh() {
 if(state.busy||$('appView').classList.contains('hidden')||AccessUI.hold())return;
 state.busy=true;$('refresh').disabled=true;
 try {
  if(!await getSession())return;
  await LicenseUI.load();
  state.data=hasPermission('monitor.read')?await api('/api/snapshot'):{expectedTargets:[],batch:null};state.error=null;
  if(!instances().some(t=>t.id===state.target))state.target=instances()[0]?.id;
  render();await AttentionUI.load();await loadHistory();await BackupUI.load();await AlertUI.load(state.page);await ManagementUI.load(state.page);await AccessUI.load(state.page);if(hasPermission('alerts.read'))await ClusterUI.load();
 }catch(error){state.error=error.message;if(ManagementUI.owns(state.page)){render();await ManagementUI.load(state.page)}else if(AlertUI.owns(state.page)){render();await AlertUI.load(state.page)}else if(state.data)render();else $('content').innerHTML='<div class="card empty">暂时无法读取采集数据，请稍后刷新。</div>';}
 finally{state.busy=false;$('refresh').disabled=false;}
}
async function loadHistory() {
 if(!state.target || state.page!=='performance'){historyRequest?.controller.abort();historyRequest=null;return;}
 const target=state.target,hours=state.hours,user=state.userId,key=JSON.stringify([user,target,hours]);
 if(historyRequest?.key===key)return;
 historyRequest?.controller.abort();
 const request={key,controller:new AbortController()};historyRequest=request;
 const current=()=>historyRequest===request&&state.userId===user&&state.page==='performance'&&state.target===target&&state.hours===hours;
 try{const history=await api(`/api/history?target=${encodeURIComponent(target)}&hours=${hours}`,null,{signal:request.controller.signal,timeoutMs:60000});if(current()){state.history=history;state.error=null;render();}}
 catch(error){if(current()&&!request.controller.signal.aborted){state.error=error.name==='AbortError'?'历史查询超时，请稍后重试。':error.message;render();}}
 finally{if(historyRequest===request)historyRequest=null;}
}
const mfaLogin=document.createElement('details');mfaLogin.className='mfa-login';mfaLogin.innerHTML='<summary>已启用多因素认证？填写验证码</summary><input id="loginCode" aria-label="动态验证码或恢复码" autocomplete="one-time-code" maxlength="128" placeholder="6 位动态验证码或一次性恢复码">';$('loginSubmit').before(mfaLogin);
$('loginForm').addEventListener('submit',async event=>{event.preventDefault();$('loginSubmit').disabled=true;$('loginError').textContent='';try{if(!state.csrf)await getSession();await api('/api/login',{username:$('username').value.trim(),password:$('password').value,code:$('loginCode').value.trim()});$('password').value='';$('loginCode').value='';await getSession();await refresh();}catch(error){$('loginError').textContent=error.message;}finally{$('loginSubmit').disabled=false;}});
$('logout').addEventListener('click',async()=>{try{await api('/api/logout',{});showLogin();await getSession();}catch(error){$('connectionBanner').classList.remove('hidden');$('connectionBanner').textContent=error.message;}});
$('refresh').addEventListener('click',refresh);
$('engineFilter').addEventListener('change',event=>{state.engine=event.target.value;if(!instances().some(t=>t.id===state.target))state.target=instances()[0]?.id;render();loadHistory();ClusterUI.load();});
document.addEventListener('click',event=>{
 const page=event.target.closest('[data-page]'),engine=event.target.closest('[data-engine]'),target=event.target.closest('[data-target]');
 if(page){const next=pageAllowed(page.dataset.page)?page.dataset.page:defaultPage(page.dataset.page);if(!next)return;state.page=next;if(page.dataset.alertSection)AlertUI.tab=page.dataset.alertSection;render(true);AttentionUI.load();loadHistory();BackupUI.load();AlertUI.load(state.page,true);ManagementUI.load(state.page,true);AccessUI.load(state.page,true);if(hasPermission('alerts.read'))ClusterUI.load();}
 if(engine){state.engine=engine.dataset.engine;$('engineFilter').value=state.engine;if(!instances().some(t=>t.id===state.target))state.target=instances()[0]?.id;render();loadHistory();}
 if(target){if(targets().find(t=>t.id===target.dataset.target)?.kind==='listener'){ClusterUI.openForTarget(target.dataset.target);return;}else{state.target=target.dataset.target;state.page='inventory';}render();}
});
document.addEventListener('change',event=>{if(event.target.id==='targetSelect'){state.target=event.target.value;render();loadHistory();}if(event.target.id==='rangeSelect'){state.hours=Number(event.target.value);render();loadHistory();}});
document.addEventListener('input',event=>{if(event.target.id==='search'){state.search=event.target.value;render();}});
AccessUI.startActivation();
getSession().then(authenticated=>{if(authenticated)refresh();}).catch(()=>{$('loginError').textContent='暂时无法连接 Portal，请稍后重试。';});
setInterval(refresh,20000);
setInterval(()=>{if(state.data && !$('appView').classList.contains('hidden') && targets().some(t=>age(t)>180))render();},5000);
