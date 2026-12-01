'use strict';
// Membership comes from AG identifiers and replica identifiers; display names are never group keys.
const ClusterUI=(()=>{
 const known=new Map();
 let selected=null,filters={environment:'',status:'',search:''},alertResult=null,alertError='',alertBusy=false,sequence=0;
 const yes=v=>v===true||v===1||v==='1';
 const norm=v=>String(v??'').trim().toLowerCase();
 const groupId=r=>norm(r.group_id);
 const key=(environment,id)=>JSON.stringify([environment,id]);
 const fresh=t=>!!t?.observedAt&&!state.error&&age(t)>=-30&&age(t)<=180;
 const available=(t,q)=>fresh(t)&&t.connected===true&&queryOk(t,q);
 const stamp=t=>new Date(t?.observedAt??0).getTime()||0;
 const endpoint=t=>{const text=String(t?.endpoint??''),at=text.lastIndexOf(':');return {host:norm(text.slice(0,at)),port:Number(text.slice(at+1))};};
 const sameHost=(a,b)=>a===b||(!a.includes('.')&&!a.includes('\\')&&a===b.split('.')[0]);
 const rank={bad:0,warn:1,unknown:2,ok:3};
 const sortGroups=(a,b)=>rank[a.status[1]]-rank[b.status[1]]||a.environment.localeCompare(b.environment,'zh-CN')||a.name.localeCompare(b.name,'zh-CN')||a.id.localeCompare(b.id);
 const mode=r=>({SYNCHRONOUS_COMMIT:'同步提交',ASYNCHRONOUS_COMMIT:'异步提交',CONFIGURATION_ONLY:'仅配置'}[r?.availability_mode_desc]??r?.availability_mode_desc??'—');
 const role=r=>({PRIMARY:'主副本',SECONDARY:'辅助副本',RESOLVING:'角色解析中'}[r?.role_desc]??'角色未知');
 function connection(t){
  if(!t)return ['未采集该副本','unknown'];
  if(!fresh(t))return [state.error?'采集连接中断':!t.observedAt?'等待采集':age(t)<-30?'时钟偏差':'数据过期','unknown'];
  return t.connected?['连接正常','ok']:['SQL 连接失败','bad'];
 }
 function memberStatus(m,g){
  const c=connection(m.target);if(c[1]!=='ok')return c;
  if(!available(m.target,'ag_replicas')||!m.local)return ['缺少本地副本视图','unknown'];
  const r=m.local;
  if(r.connected_state_desc==='DISCONNECTED'||r.synchronization_health_desc==='NOT_HEALTHY')return ['副本同步异常','bad'];
  if(r.synchronization_health_desc==='PARTIALLY_HEALTHY'||r.role_desc==='RESOLVING')return ['同步需关注','warn'];
  if(r.connected_state_desc!=='CONNECTED'||r.synchronization_health_desc!=='HEALTHY'||!['PRIMARY','SECONDARY'].includes(r.role_desc))return ['副本状态未知','unknown'];
  if(!available(m.target,'ag_databases'))return ['数据库同步数据缺失','unknown'];
  const dbs=rows(m.target,'ag_databases').filter(r=>yes(r.is_local)&&groupId(r)===g.id);
  if(dbs.some(r=>yes(r.is_suspended)||r.synchronization_health_desc==='NOT_HEALTHY'))return ['数据库同步异常','bad'];
  if(dbs.some(r=>r.synchronization_health_desc==='PARTIALLY_HEALTHY'))return ['数据库同步需关注','warn'];
  if(dbs.some(r=>r.synchronization_health_desc!=='HEALTHY'))return ['数据库同步状态未知','unknown'];
  return ['同步正常','ok'];
 }
 function build(){
  const all=targets().filter(t=>(t.databaseType??'sqlserver')==='sqlserver'),nodes=all.filter(t=>t.kind==='instance'),groups=new Map(),unidentified=[];
  for(const id of known.keys())if(!nodes.some(t=>t.id===id))known.delete(id);
  for(const t of nodes){
   const signature=key(t.environment,t.endpoint);
   if(known.get(t.id)?.signature!==signature)known.delete(t.id);
   // Failed collection preserves membership in this browser session, never a previous healthy state.
   if(t.connected&&queryOk(t,'ag_replicas'))known.set(t.id,{signature,replicas:rows(t,'ag_replicas'),listeners:queryOk(t,'listeners')?rows(t,'listeners'):known.get(t.id)?.listeners??[]});
   const metadata=known.get(t.id);
   if(!metadata?.replicas.some(r=>groupId(r))){
    if(!available(t,'ag_replicas')||metadata?.replicas.length)unidentified.push(t);
    continue;
   }
   for(const r of metadata.replicas){
    const id=groupId(r);if(!id)continue;
    const environment=t.environment??'default',k=key(environment,id);
    if(!groups.has(k))groups.set(k,{key:k,id,environment,name:r.ag_name||'未命名 AG',members:new Map(),reports:new Map()});
    const g=groups.get(k),rid=norm(r.replica_id)||norm(r.replica_server_name);if(!rid)continue;
    if(!g.members.has(rid))g.members.set(rid,{id:rid,name:r.replica_server_name||'未知节点',candidates:[],config:r});
    const m=g.members.get(rid);g.reports.set(t.id,{target:t,metadata});
    if(yes(r.is_local))m.candidates.push(t);
   }
  }
  const list=[...groups.values()];
  for(const g of list){
   g.members=[...g.members.values()].map(m=>{
    m.candidates.sort((a,b)=>Number(available(b,'ag_replicas'))-Number(available(a,'ag_replicas'))||stamp(b)-stamp(a));
    m.target=m.candidates[0];
    if(!m.target){
     // Only use an unambiguous configured endpoint as a connection hint; roles still require a local DMV row.
     const matches=nodes.filter(t=>t.environment===g.environment&&(norm(rows(t,'identity')[0]?.server_name)===norm(m.name)||sameHost(norm(m.name),endpoint(t).host)));
     if(matches.length===1)m.target=matches[0];
    }
    m.local=available(m.target,'ag_replicas')?rows(m.target,'ag_replicas').find(r=>groupId(r)===g.id&&(norm(r.replica_id)||norm(r.replica_server_name))===m.id&&yes(r.is_local)):null;
    m.status=memberStatus(m,g);return m;
   }).sort((a,b)=>Number(b.local?.role_desc==='PRIMARY')-Number(a.local?.role_desc==='PRIMARY')||a.name.localeCompare(b.name));
   const listeners=new Map();
   for(const {metadata} of g.reports.values())for(const l of metadata.listeners.filter(r=>groupId(r)===g.id)){
    const id=norm(l.listener_id)||key(norm(l.dns_name),l.port);if(!listeners.has(id))listeners.set(id,l);
   }
   g.listeners=[...listeners.values()].map(l=>{
    const matches=all.filter(t=>t.kind==='listener'&&t.environment===g.environment&&sameHost(norm(l.dns_name),endpoint(t).host)&&Number(l.port)===endpoint(t).port);
    const target=matches.length===1?matches[0]:null;
    return {...l,target,status:matches.length>1?['入口匹配不唯一','unknown']:target?connection(target):['未接入入口监测','unknown']};
   });
   g.primary=g.members.filter(m=>m.local?.role_desc==='PRIMARY');
   g.databaseRows=g.members.flatMap(m=>rows(m.target,'ag_databases').filter(r=>yes(r.is_local)&&groupId(r)===g.id).map(r=>({...r,member:m})));
   g.databaseCount=new Set(g.databaseRows.map(r=>norm(r.group_database_id)||r.database_name)).size;
   g.observedCount=g.members.filter(m=>!!m.local).length;
   const statuses=[...g.members.map(m=>m.status),...g.listeners.map(l=>l.status)];
   g.status=statuses.some(s=>s[1]==='bad')?['存在异常','bad']:statuses.some(s=>s[1]==='warn')?['需要关注','warn']:statuses.some(s=>s[1]==='unknown')||g.primary.length!==1?['状态待确认','unknown']:['同步正常','ok'];
   g.notes=[];
   if([...g.reports.values()].some(r=>r.target.topologyLimited)){g.notes.push('当前权限仅展示授权实例的本地 AG 视图，其他副本与 Listener 元数据已隐藏，不能据此确认完整集群健康。');if(g.status[1]==='ok')g.status=['拓扑视图受限','unknown'];}
   if(g.primary.length!==1)g.notes.push(g.primary.length>1?'不同采样报告了多个主副本，请核对是否正在切换。':'尚未从有效本地视图确认主副本。');
   if(g.observedCount<g.members.length)g.notes.push(`${g.members.length-g.observedCount} 个副本缺少有效本地视图。`);
   if([...g.reports.values()].some(r=>!available(r.target,'listeners')))g.notes.push('部分节点未取得有效 Listener 元数据。');
   if(g.status[1]==='ok'&&g.notes.length)g.status=['状态待确认','unknown'];
   g.targetIds=[...new Set([...g.members.flatMap(m=>m.candidates.map(t=>t.id).concat(m.target?[m.target.id]:[])),...g.listeners.flatMap(l=>l.target?[l.target.id]:[])])].sort();
  }
  return {groups:list.sort(sortGroups),unidentified};
 }
 function filter(groups){return groups.filter(g=>(!filters.environment||g.environment===filters.environment)&&(!filters.status||(filters.status==='attention'?['bad','warn'].includes(g.status[1]):g.status[1]===filters.status))&&[g.environment,g.name,g.id,...g.members.map(m=>m.name),...g.listeners.map(l=>l.dns_name)].join(' ').toLowerCase().includes(filters.search.toLowerCase().trim()));}
 function missing(nodes){return nodes.length?card('尚未确认 AG 归属的实例',`<div class="data-note">以下实例未取得有效 AG 元数据，暂不计入已发现的可用性组。请检查采集状态和权限。</div>`+table(['实例','环境','当前采集状态','操作'],nodes.map(t=>`<tr><td>${esc(t.name)}<span class="subtext mono">${esc(t.endpoint)}</span></td><td>${esc(t.environment)}</td><td>${badge(...(connection(t)[1]==='ok'?['AG 元数据缺失','unknown']:connection(t)))}</td><td><button data-target="${esc(t.id)}">查看实例</button></td></tr>`).join(''))):'';}
 function listPage(model){
  const gs=model.groups,visible=filter(gs),environments=[...new Set(gs.map(g=>g.environment))].sort();
  if(filters.environment&&!environments.includes(filters.environment))environments.push(filters.environment);
  return `<div class="kpis">${kpi('已发现可用性组',gs.length,'按环境与 AG 唯一标识区分')}${kpi('需要关注',gs.filter(g=>['bad','warn'].includes(g.status[1])).length,'异常组优先显示','orange')}${kpi('状态待确认',gs.filter(g=>g.status[1]==='unknown').length,'缺失、过期或角色待确认')}${kpi('所属环境',new Set(gs.map(g=>g.environment)).size,'同一环境可包含多个 AG')}</div>`+
   card('集群总览',`<div class="cluster-filters"><label>所属环境<select id="clusterEnvironment"><option value="">全部环境</option>${environments.map(e=>`<option ${e===filters.environment?'selected':''} value="${esc(e)}">${esc(e)}</option>`).join('')}</select></label><label>健康状态<select id="clusterStatus">${[['','全部状态'],['attention','需要关注'],['unknown','状态待确认'],['ok','同步正常']].map(([v,n])=>`<option value="${v}" ${v===filters.status?'selected':''}>${n}</option>`).join('')}</select></label><label class="cluster-search">搜索集群或节点<input id="clusterSearch" type="search" maxlength="120" value="${esc(filters.search)}" placeholder="环境、AG 名称 / ID、节点、Listener"></label><button data-cluster-reset>清除筛选</button></div><div class="data-note">显示 ${visible.length} / ${gs.length} 个 AG。每行对应一个可用性组；一套 Windows 集群中的多个 AG 会分别展示。</div><div class="cluster-table">`+
   table(['所属环境 / 可用性组','同步状态','当前主副本','有效视图 / 副本数','已观察数据库','Listener','操作'],visible.map(g=>`<tr data-cluster-row="${esc(g.key)}"><td><strong>${esc(g.name)}</strong><span class="subtext">${esc(g.environment)}</span><span class="subtext mono" title="${esc(g.id)}">AG ${esc(g.id.slice(0,8))}…</span></td><td>${badge(...g.status)}</td><td>${esc(g.primary.length===1?g.primary[0].name:g.primary.length>1?'角色存在冲突':'待确认')}</td><td>${g.observedCount} / ${g.members.length}</td><td>${g.databaseRows.length?g.databaseCount:'—'}</td><td>${g.listeners.length?g.listeners.map(l=>`${esc(l.dns_name)}:${esc(l.port)}`).join('<br>'):'未配置 / 未取得'}</td><td><button data-cluster-open="${esc(g.key)}">查看详情</button></td></tr>`).join(''))+`</div>${gs.length?'':'<div class="data-note">暂无可用性组元数据。已接入实例采集成功后会自动识别，不需要手工创建 AG。</div>'}`)+missing(model.unidentified);
 }
 function topology(g){
  return card('Listener 与副本拓扑',`<div class="cluster-topology"><div class="cluster-listeners">${g.listeners.map(l=>`<div class="topology-listener"><span class="eyebrow">LISTENER</span><strong>${esc(l.target?.endpoint??l.dns_name+':'+l.port)}</strong>${badge(...l.status)}<small class="subtext">当前落点：${available(l.target,'identity')?esc(rows(l.target,'identity')[0]?.server_name??'未知'):'未知'}</small></div>`).join('')||'<div class="small-note">尚未配置 Listener，或暂未取得其元数据。</div>'}</div><div class="topology-connector">↓</div><div class="cluster-nodes">${g.members.map(m=>`<article class="node-card ${m.local?.role_desc==='PRIMARY'?'primary':''}"><div class="replica-mode">${esc(role(m.local))}</div><strong>${esc(m.name)}</strong><p class="mono">${esc(m.target?.endpoint??'未匹配到已接入实例')}</p><div class="node-foot">${badge(...m.status)}<span class="muted">${esc(mode(m.local??m.config))}</span></div><span class="subtext">${m.target?`最近采集 ${esc(date(m.target.observedAt))}`:'请在接入配置中添加此副本实例'}</span></article>`).join('')}</div></div><div class="topology-note">角色来自各节点的有效本地视图，主副本优先展示。采样间隔内的切换可能尚未反映；缺少或过期的数据不会显示为同步正常。</div>`);
 }
 function databases(g){
  const body=g.members.flatMap(m=>{
   if(!available(m.target,'ag_databases')||!m.local)return [`<tr><td>${esc(m.name)}</td><td colspan="6">${badge('缺少有效同步采样','unknown')}<span class="subtext">${esc(date(m.target?.observedAt))}</span></td></tr>`];
   const dbs=g.databaseRows.filter(r=>r.member===m);
   return dbs.map(r=>`<tr><td><strong>${esc(r.database_name??'未知数据库')}</strong><span class="subtext">${esc(m.name)}</span></td><td>${badge(r.synchronization_state_desc??'未知',r.synchronization_health_desc==='HEALTHY'&&!yes(r.is_suspended)?'ok':'warn')}</td><td>${esc(r.synchronization_health_desc??'未知')}<span class="subtext">${yes(r.is_suspended)?'已挂起':'未挂起'}</span></td><td>${fmt(r.log_send_queue_size)} KiB</td><td>${fmt(r.redo_queue_size)} KiB</td><td>${fmt(r.redo_rate)} KiB/s</td><td>${esc(clock(m.target.observedAt))}</td></tr>`);
  }).join('');
  return card('当前 AG 的数据库同步',table(['数据库 / 副本','同步状态','健康 / 挂起','发送队列','重做队列','重做速率','采样时间'],body)+'<div class="data-note">只显示当前 AG 的本地数据库视图。异步副本同步中且健康时不直接判为异常；队列和速率不能直接等同于业务 RPO / RTO。</div>');
 }
 function alertsPanel(g){
  const matching=alertResult?.scope===scope(g),items=matching?alertResult.items:[];
  return card('关联实例告警 · 最近一个月',`<div class="data-note">按此 AG 关联的已接入实例与 Listener 查询。历史告警目前按实例保存，同一实例承载其他 AG 时，可能包含它们的告警；不将其标为当前 AG 的专属告警。</div>${alertError?`<div class="cluster-alert-error" role="alert">${esc(alertError)} <button data-cluster-alert-retry>重试</button></div>`:''}`+
   (!matching?`<div class="padded">${alertBusy?'正在读取关联告警…':'关联告警尚未加载。'}</div>`:table(['级别 / 状态','实例 / 入口','告警','触发时间','恢复时间','操作'],items.map(r=>`<tr><td>${badge(r.severity==='critical'?'严重':'警告',r.severity==='critical'?'bad':'warn')}<span class="subtext">${r.resolved_at?'已恢复':'未恢复'}</span></td><td>${esc(r.target_name)}</td><td>${esc(r.title)}</td><td>${esc(date(r.triggered_at))}</td><td>${r.resolved_at?esc(date(r.resolved_at)):'—'}</td><td><button data-cluster-alert="${esc(r.id)}" data-cluster-alert-target="${esc(r.target_id)}">查看详情</button></td></tr>`).join(''))+`<div class="data-note">共 ${alertResult.total} 条，展示最近 ${items.length} 条。${alertResult.failed?'部分对象查询失败，当前数量不完整。':''}查看全部历史：${g.targetIds.map(id=>`<button class="link-button" data-cluster-alert-target="${esc(id)}">${esc(targets().find(t=>t.id===id)?.name??id)}</button>`).join(' · ')}</div>`));
 }
 function detail(g){
  return `<div class="cluster-detail-heading"><button data-cluster-back>← 返回集群总览</button><div><h2>${esc(g.environment)} · ${esc(g.name)}</h2><span class="small-note mono">AG ID：${esc(g.id)}</span></div>${badge(...g.status)}</div>${g.notes.length?`<div class="callout">${g.notes.map(esc).join(' ')}</div>`:''}`+topology(g)+databases(g)+
   card('当前 AG 的副本配置',table(['副本','角色','提交模式','故障转移模式','副本连接','实例'],g.members.map(m=>`<tr><td>${esc(m.name)}</td><td>${esc(role(m.local))}</td><td>${esc(mode(m.local??m.config))}</td><td>${esc((m.local??m.config)?.failover_mode_desc??'—')}</td><td>${esc(m.local?.connected_state_desc??'未知')}</td><td>${m.target?`<button data-target="${esc(m.target.id)}">查看实例</button>`:'未接入'}</td></tr>`).join(''))+'<div class="data-note">缺少有效采样时，提交与故障转移配置仅作已发现信息参考，当前角色与连接显示未知。</div>')+alertsPanel(g);
 }
 function renderPage(){const model=build(),g=model.groups.find(g=>g.key===selected);return selected?(g?detail(g):`<div class="callout">所选 AG 当前没有可用的归属信息，或其监控配置已更改。</div><button data-cluster-back>返回集群总览</button>`+missing(model.unidentified)):listPage(model);}
 function compact(){const model=build(),gs=model.groups;return card('高可用集群',gs.length?`<div class="cluster-compact">${gs.slice(0,4).map(g=>`<button data-cluster-open="${esc(g.key)}"><span><strong>${esc(g.name)}</strong><small>${esc(g.environment)} · ${g.observedCount}/${g.members.length} 个副本视图</small></span>${badge(...g.status)}</button>`).join('')}</div>`:'<div class="padded small-note">尚未收到有效 AG 元数据。</div>','<button class="link-button" data-cluster-list>查看全部 →</button>');}
 const scope=g=>JSON.stringify([g.key,g.targetIds]);
 async function load(){
  if(state.page!=='topology'||!selected||!['all','sqlserver'].includes(state.engine))return;
  const g=build().groups.find(g=>g.key===selected);if(!g)return;
  const token=++sequence,k=scope(g);alertBusy=true;alertError='';render();
  let index=0;const results=[];
  await Promise.all(Array.from({length:Math.min(4,g.targetIds.length)},async()=>{while(index<g.targetIds.length&&token===sequence&&state.page==='topology'){const target=g.targetIds[index++];try{results.push({target,result:await api('/api/alerts?'+new URLSearchParams({target,page:'1'}))});}catch(e){results.push({target,error:e.message});}}}));
  if(token!==sequence||state.page!=='topology'||selected!==g.key||scope(build().groups.find(x=>x.key===selected)??{key:'',targetIds:[]})!==k)return;
  const failed=results.filter(r=>r.error),items=results.flatMap(r=>r.result?.items??[]);
  alertResult={scope:k,total:results.reduce((n,r)=>n+(r.result?.total??0),0),failed:failed.length,items:items.sort((a,b)=>b.triggered_at.localeCompare(a.triggered_at)||b.id.localeCompare(a.id)).slice(0,20)};
  alertError=failed.length?`${failed.length} 个对象的告警查询失败，请重试。`:'';alertBusy=false;render();
 }
 function clear(){known.clear();selected=null;filters={environment:'',status:'',search:''};alertResult=null;alertError='';alertBusy=false;sequence++;}
 function open(k){selected=k;alertResult=null;alertError='';state.page='topology';state.engine='sqlserver';$('engineFilter').value='sqlserver';render(true);load();}
 function openForTarget(id){const g=build().groups.find(g=>g.targetIds.includes(id));if(g)open(g.key);else{selected=null;state.page='topology';render(true);}}
 document.addEventListener('click',async e=>{
  const button=e.target.closest('[data-cluster-open],[data-cluster-back],[data-cluster-list],[data-cluster-reset],[data-cluster-alert-target],[data-cluster-alert-retry]');if(!button)return;
  if(button.hasAttribute('data-cluster-open')){open(button.dataset.clusterOpen);return;}
  if(button.hasAttribute('data-cluster-back')||button.hasAttribute('data-cluster-list')){selected=null;sequence++;alertBusy=false;state.page='topology';render(true);return;}
  if(button.hasAttribute('data-cluster-reset')){filters={environment:'',status:'',search:''};render(true);return;}
  if(button.hasAttribute('data-cluster-alert-retry')){load();return;}
  if(button.hasAttribute('data-cluster-alert-target')){
   state.page='alertHistory';AlertUI.tab='history';AlertUI.page=1;AlertUI.detail=null;AlertUI.filters={range:'month',status:'',severity:'',target:button.dataset.clusterAlertTarget,rule:'',search:'',from:'',to:''};render(true);await AlertUI.load(state.page,true);
   if(button.dataset.clusterAlert&&state.page==='alertHistory')try{AlertUI.detail=await api('/api/alerts/'+button.dataset.clusterAlert);if(state.page==='alertHistory'){render(true);document.querySelector('.incident-drawer')?.focus();}}catch(err){AlertUI.error=err.message;render(true);}
  }
 });
 document.addEventListener('change',e=>{if(e.target.id==='clusterEnvironment')filters.environment=e.target.value;else if(e.target.id==='clusterStatus')filters.status=e.target.value;else return;render(true);});
 document.addEventListener('input',e=>{if(e.target.id==='clusterSearch'){filters.search=e.target.value;render();}});
 return {render:renderPage,compact,build,load,clear,openForTarget};
})();
