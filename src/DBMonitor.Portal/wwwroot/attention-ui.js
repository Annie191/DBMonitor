'use strict';
const AttentionUI=(()=>{
 let meta=null,error='',sequence=0,expanded=false,loadedAt=0;
 const rank={bad:0,warn:1,unknown:2};
 function clear(){meta=null;error='';loadedAt=0;expanded=false;sequence++;}
 async function load(){
  if(!['overview','alerts'].includes(state.page))return;
  if(!hasPermission('alerts.read')){clear();return;}
  const token=++sequence;
  try{const result=await api('/api/alerts/overview');if(token!==sequence||!['overview','alerts'].includes(state.page))return;meta=result;loadedAt=Date.now();error='';render();}
  catch(e){if(token===sequence&&['overview','alerts'].includes(state.page)){error=e.message;render();}}
 }
 function activeChecks(){
  if(!hasPermission('alerts.read')||!Array.isArray(meta?.activeChecks))return [];
  return meta.activeChecks.filter(incident=>targets().some(t=>t.id===incident.target_id)&&hasPermission('alerts.read',incident.target_id));
 }
 function coverageStatus(){
  const incomplete=(message,warning=false)=>({message,warning,complete:false});
  if(!hasPermission('alerts.read'))return incomplete('当前账号仅显示采样检查；未授予告警读取权限。');
  if(error)return incomplete('服务端告警读取失败，以下保留上次记录；不能据此判断已经恢复。',true);
  if(!meta)return incomplete('正在读取服务端未恢复告警…');
  if(!Array.isArray(meta.activeChecks))return incomplete('服务端暂未提供完整活动告警清单，无法确认全部未恢复告警。',true);
  if(!Array.isArray(meta.attention))return incomplete('服务端暂未提供告警摘要，告警覆盖范围不完整。',true);
  const tick=Date.parse(meta.engineTick??'');
  if(meta.engineError||!Number.isFinite(tick)||Date.now()-tick>60000||Date.now()-loadedAt>60000)return incomplete('告警检测或摘要更新状态需检查，未恢复记录可能尚未更新。',true);
  return {message:'合并当前采样与有权查看的服务端未恢复告警；阈值与恢复状态以服务端规则为准。',warning:false,complete:true};
 }
 function checkNotice(){return coverageStatus().message;}
 function model(){
  const problems=issues(),items=[];
  for(const target of targets()){
   const current=problems.filter(p=>p.targetId===target.id);
   const incident=hasPermission('alerts.read',target.id)&&Array.isArray(meta?.attention)?meta.attention.find(a=>a.target_id===target.id):null;
   if(!current.length&&!incident)continue;
   const types=current.map(p=>p.type);if(incident)types.push(incident.severity==='critical'?'bad':'warn');
   const type=types.sort((a,b)=>rank[a]-rank[b])[0];
   const represented={stale:'数据过期',connection:'连接失败',ag_replica:'AG 副本状态异常'}[incident?.rule_id];
   const reasons=[...new Set([...(incident?[incident.title]:[]),...current.filter(p=>p.title!==represented).map(p=>p.title)])];
   items.push({target,current,incident,type,reasons});
  }
  return items.sort((a,b)=>rank[a.type]-rank[b.type]||(Date.parse(a.incident?.active_since)||Infinity)-(Date.parse(b.incident?.active_since)||Infinity)||a.target.name.localeCompare(b.target.name,'zh-CN'));
 }
 function duration(since){
  const seconds=(Date.now()-new Date(since))/1000;
  if(!since||!Number.isFinite(seconds)||seconds<0)return '起始时间未知';
  const minutes=Math.floor(seconds/60),hours=Math.floor(minutes/60),days=Math.floor(hours/24);
  return days?`${days} 天 ${hours%24} 小时`:hours?`${hours} 小时 ${minutes%60} 分钟`:minutes?`${minutes} 分钟`:'不足 1 分钟';
 }
 function renderCard(){
  const items=model(),shown=expanded?items:items.slice(0,8),coverage=coverageStatus();
  const notice=coverage.message;
  const body=shown.length?`<div class="attention-list">${shown.map(({target,incident,type,reasons})=>`<div class="attention-row" data-attention-row="${esc(target.id)}"><div class="attention-main"><div class="attention-name"><strong>${esc(target.name)}</strong>${badge(type==='bad'?'严重':type==='warn'?'关注':'状态未知',type)}</div><div class="attention-location">${esc(target.environment??'')} · ${target.kind==='listener'?'Listener':target.databaseType==='mysql'?'MySQL 实例':'SQL Server 实例'} · ${esc(target.endpoint)}</div><div class="attention-reason">${reasons.map(esc).join('；')}</div><div class="attention-time">${incident?`未恢复 ${fmt(incident.active_count)} 条 · 最早持续 ${esc(duration(incident.active_since))}<span title="未恢复告警中最早记录的首次异常时间"> · 自 ${esc(date(incident.active_since))}</span>`:'当前采样发现 · 起始时间未知'}</div></div><div class="attention-actions">${incident?`<button data-attention-alert="${esc(target.id)}">查看告警</button>`:''}<button data-attention-target="${esc(target.id)}">${target.kind==='listener'?'查看集群':'性能详情'}</button></div></div>`).join('')}</div>`:`<div class="attention-empty">${targets().length?'当前采样未发现需要关注的实例':'尚未接入监控对象'}${coverage.complete&&meta.attention.length===0&&meta.activeChecks.length===0?'<span>当前可见对象没有未恢复告警。</span>':''}</div>`;
  return `<section class="card attention-card"><div class="card-head"><h2>需要关注的实例</h2><span class="small-note">${items.length} 个对象</span></div><p class="attention-note ${coverage.warning?'attention-warning':''}">${esc(notice)}</p>${body}${items.length>8?`<div class="attention-more"><button data-attention-more>${expanded?'收起':`查看全部 ${items.length} 个对象`}</button></div>`:''}</section>`;
 }
 document.addEventListener('click',event=>{
  if(event.target.closest('[data-attention-more]')){expanded=!expanded;render();return;}
  const alert=event.target.closest('[data-attention-alert]'),target=event.target.closest('[data-attention-target]');
  if(!alert&&!target)return;
  const id=alert?.dataset.attentionAlert??target.dataset.attentionTarget,selected=targets().find(t=>t.id===id);if(!selected)return;
  state.engine=selected.databaseType??'sqlserver';$('engineFilter').value=state.engine;
  if(alert){
   if(!hasPermission('alerts.read',id))return;
   state.page='alertHistory';AlertUI.tab='history';AlertUI.page=1;AlertUI.detail=null;
   AlertUI.filters={range:'month',status:'active',severity:'',target:id,rule:'',search:'',from:'',to:''};
   AlertUI.list=null;render(true);AlertUI.load(state.page,true);
  }else if(selected.kind==='listener')ClusterUI.openForTarget(id);
  else{state.target=id;state.page='performance';render();loadHistory();}
 });
 return {clear,load,activeChecks,checkNotice,render:renderCard};
})();
