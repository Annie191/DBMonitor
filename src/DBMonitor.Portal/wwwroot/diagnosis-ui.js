'use strict';
const DiagnosisUI={
 id:null,data:null,visible:false,error:'',loading:false,seq:0,source:'',search:'',at:null,presented:null,reading:null,
 clear(){this.id=null;this.data=null;this.visible=false;this.seq++;this.error='';this.source='';this.search='';this.at=null;this.presented=null;this.reading=null},
 viewState(){return {id:this.id,data:this.data,loading:this.loading,error:this.error,source:this.source,search:this.search,at:this.at}},
 keepReading(){
  const incident=AlertUI.detail?.incident;
  if(!this.visible||!incident||this.id!==incident.id||state.page!=='alertHistory'||AlertUI.tab!=='history')return false;
  if(!hasPermission('alerts.read',incident.target_id)){this.clear();AlertUI.detail=null;return false}
  if(!hasPermission('monitor.context.read',incident.target_id)){this.clear();AlertUI.detail={...AlertUI.detail,evidence:[],evidenceNote:'当前账号没有查看 SQL 与客户端诊断的权限。'};return false}
  return !!document.querySelector('.diagnosis-drawer')&&this.presented&&Object.entries(this.viewState()).every(([key,value])=>this.presented[key]===value);
 },
 captureReading(){
  const body=document.querySelector('.diagnosis-drawer .incident-body');
  if(!body||this.presented?.id!==this.id)return null;
  const opened=new Map(this.reading?.id===this.id?this.reading.opened:[]);
  body.querySelectorAll('[data-diagnosis-event]').forEach(e=>opened.set(e.dataset.diagnosisEvent,e.open));
  const bounds=body.getBoundingClientRect(),anchor=[...body.querySelectorAll('[data-diagnosis-event]')].find(e=>{const r=e.getBoundingClientRect();return r.bottom>bounds.top&&r.top<bounds.bottom});
  const active=document.activeElement,focus=body.contains(active)?active:null;
  const controls={};for(const id of ['diagnosisSource','diagnosisSearch','diagnosisPoint'])if(document.getElementById(id))controls[id]=document.getElementById(id).value;
  this.reading={id:this.id,opened,scroll:body.scrollTop,coverage:body.querySelector('.diagnosis-coverage')?.open,controls,model:this.presented,
   anchor:anchor?{key:anchor.dataset.diagnosisEvent,offset:anchor.getBoundingClientRect().top-bounds.top}:null,
   focus:focus?{id:focus.id,refresh:focus.hasAttribute('data-diagnosis-refresh'),start:focus.selectionStart,end:focus.selectionEnd}:null};
  return this.reading;
 },
 restoreReading(saved){
  const body=document.querySelector('.diagnosis-drawer .incident-body');if(!saved||!body||saved.id!==this.id)return;
  body.querySelectorAll('[data-diagnosis-event]').forEach(e=>{if(saved.opened.has(e.dataset.diagnosisEvent))e.open=saved.opened.get(e.dataset.diagnosisEvent)});
  if(saved.coverage!==undefined&&body.querySelector('.diagnosis-coverage'))body.querySelector('.diagnosis-coverage').open=saved.coverage;
  for(const [id,key] of [['diagnosisSource','source'],['diagnosisSearch','search'],['diagnosisPoint','at']]){
   const control=document.getElementById(id);if(control&&saved.model[key]===this[key]&&saved.controls[id]!==undefined)control.value=saved.controls[id];
  }
  const focus=saved.focus&&(saved.focus.id?document.getElementById(saved.focus.id):saved.focus.refresh?body.querySelector('[data-diagnosis-refresh]'):null);
  if(focus&&!focus.disabled){focus.focus({preventScroll:true});if(typeof saved.focus.start==='number'&&focus.setSelectionRange)focus.setSelectionRange(saved.focus.start,saved.focus.end)}
  body.scrollTop=saved.scroll;
  if(saved.anchor){const anchor=[...body.querySelectorAll('[data-diagnosis-event]')].find(e=>e.dataset.diagnosisEvent===saved.anchor.key);if(anchor)body.scrollTop+=anchor.getBoundingClientRect().top-body.getBoundingClientRect().top-saved.anchor.offset}
 },
 async load(id){
  if(this.id!==id){this.clear();this.id=id;this.visible=true}
  const seq=++this.seq;this.loading=true;this.error='';render(true);
  try{const data=await api('/api/alerts/'+id+'/diagnosis');if(seq===this.seq&&this.id===id)this.data=data}
  catch(error){if(seq===this.seq)this.error=error.message}
  finally{if(seq===this.seq){this.loading=false;render(true)}}
 },
 drawer(detail){
  const r=detail.incident,d=this.id===r.id?this.data:null;
  this.presented=this.viewState();
  return `<div class="incident-overlay" data-alert-overlay><aside class="incident-drawer diagnosis-drawer" role="dialog" aria-modal="true" aria-labelledby="incidentDetailTitle" tabindex="-1"><header class="incident-header"><div><span class="eyebrow">INCIDENT DIAGNOSIS</span><h2 id="incidentDetailTitle">${esc(r.target_name)} · 关联诊断</h2></div><button data-alert-close>关闭详情</button></header><div class="incident-body"><div class="diagnosis-toolbar"><button data-diagnosis-back>返回告警详情</button><button data-diagnosis-refresh ${this.loading?'disabled':''}>${this.loading?'正在读取…':'刷新证据'}</button>${d?`<a class="diagnosis-export" href="/api/alerts/${encodeURIComponent(r.id)}/diagnosis-export" download>导出诊断 JSON</a>`:''}</div>${this.error?`<p class="alert-message error" role="alert">${esc(this.error)}</p>`:''}${d?this.content(d):'<p class="empty">正在读取受权限保护的日志与证据…</p>'}</div></aside></div>`;
 },
 content(d){
  const labels={error_log:'SQL Server Error Log',system_health:'system_health / XEL',alert:'告警状态',sql:'SQL 与会话'};
  const states={ok:'查询成功',partial:'部分记录 / 待续传',unavailable:'来源不可用',permission_denied:'权限不足',gap:'存在覆盖缺口',error:'采集失败'};
  const coverage=d.coverage.length?d.coverage.map(c=>`<tr><td>${esc(labels[c.coverage.source])}<span class="subtext">Agent ${esc(c.collector)}</span></td><td>${esc(states[c.coverage.status]??c.coverage.status)}</td><td>${esc(date(c.coverage.from))}<br>${esc(date(c.coverage.to))}</td><td>${esc(c.coverage.detail)}${c.coverage.errorNumber?' · 错误号 '+esc(c.coverage.errorNumber):''}</td></tr>`).join(''):'';
  const entries=[...d.timeline.map((t,i)=>({key:'alert/'+t.kind+'/'+t.time,time:t.time,source:'alert',title:({firing:'告警触发',resolved:'告警恢复',acknowledged:'人工确认'}[t.kind]??t.kind),relation:'state',text:t.detail})),
   ...d.evidence.filter(e=>e.kind!=='deadlock'||!d.logs.some(l=>l.relation==='direct'&&new Date(l.record.event.eventTime).getTime()===new Date(e.observedAt).getTime())).map(e=>({key:'sql/'+e.key,time:e.observedAt,source:'sql',title:e.kind==='deadlock'?'死锁参与者 SQL':'采样时的 SQL 与会话',relation:e.kind==='deadlock'?'direct':'clue',text:e.summary,sessions:e.sessions})),
   ...d.logs.map(l=>({key:'log/'+l.record.instanceKey+'/'+l.record.event.key,time:l.record.event.eventTime,source:l.record.event.source,title:l.record.event.name,relation:l.relation,text:l.record.event.message,sessions:l.record.event.sessions,collected:l.record.collectedAt,received:l.record.receivedAt,collector:l.record.collectorId,instance:l.record.instanceKey,error:l.record.event.errorNumber,session:l.record.event.sessionId,truncated:l.record.event.truncated}))]
   .sort((a,b)=>new Date(a.time)-new Date(b.time));
  const found=entries.filter(e=>(!this.source||e.source===this.source)&&(!this.search||JSON.stringify(e).toLocaleLowerCase().includes(this.search.toLocaleLowerCase()))&&(!this.at||Math.abs(new Date(e.time)-new Date(this.at))<=60000));
  return `<p class="context-note">${esc(d.note)}</p><p><strong>关联时间</strong> ${esc(date(d.from))} — ${esc(date(d.to))}（北京时间）</p>${d.truncated?'<p class="alert-message">已达到展示或保存上限，当前结果不代表全部记录。</p>':''}<div class="diagnosis-legend"><span>直接证据：死锁事件匹配</span><span>关联线索：同期日志 / SQL</span><span>待核实：历史实例身份未确认</span></div><p class="small-note">查看时保留当前内容；点击“刷新证据”获取最新日志。</p><h3>同期性能采样</h3>${this.chart(d.metrics)}<details class="diagnosis-coverage" open><summary>来源覆盖情况 · 查询成功不等于整个告警时段完整覆盖</summary>${coverage?table(['来源','状态','本次查询区间','说明'],coverage):'<p class="data-note">此时段未收到日志采集状态。可能尚未升级 Agent、未分配实例、采集失败或记录已过保留期；不能据此认定没有数据库错误。</p>'}<p class="small-note">${d.notConnected.map(esc).join('；')}</p></details><h3>统一时间线</h3><div class="diagnosis-filters"><label>来源<select id="diagnosisSource"><option value="">全部来源</option>${Object.entries(labels).map(([key,label])=>`<option value="${key}" ${this.source===key?'selected':''}>${label}</option>`).join('')}</select></label><label>关键词<input id="diagnosisSearch" type="search" maxlength="100" value="${esc(this.search)}" placeholder="错误号、SQL、客户端、用户"></label><button data-diagnosis-filter>筛选</button>${this.at?'<button data-diagnosis-reset-time>清除时间定位</button>':''}</div><p class="small-note">${found.length} 条${this.at?' · 定位 '+esc(date(this.at))+' 前后 1 分钟':''}；按实际事件时间排序，展开可查看采集与接收时间。</p><div class="diagnosis-timeline">${found.length?found.map(e=>`<details class="diagnosis-event" data-diagnosis-event="${esc(e.key)}"><summary><time>${esc(date(e.time))}</time><span>${esc(labels[e.source])}<strong>${esc(e.title)}</strong></span><span class="diagnosis-relation ${e.relation==='direct'?'direct':''}">${esc({direct:'直接证据',clue:'关联线索',unverified_instance:'实例待核实',state:'状态记录'}[e.relation])}</span></summary><div class="diagnosis-event-body">${e.collected?`<p class="small-note">采集 ${esc(date(e.collected))} · 接收 ${esc(date(e.received))}<br>Agent ${esc(e.collector)} · 实例启动标识 ${esc(e.instance)}</p>`:''}${e.error||e.session?`<p>错误号 ${esc(e.error??'未提供')} · 线程 / 会话 ${esc(e.session??'未提供')}</p>`:''}<pre>${esc(e.text)}</pre>${e.truncated?'<p class="alert-message">此事件文本或参与者数量已截断。</p>':''}${(e.sessions??[]).map(s=>`<section class="diagnosis-session"><strong>会话 ${esc(s.session_id??'未知')}${s.is_victim===true||s.is_victim==='true'?' · 死锁受害者':''}</strong><p>数据库 ${esc(s.database_name??s.database_id??'未提供')} · 客户端 ${esc(s.host_name??'未提供')} · 程序 ${esc(s.program_name??'未提供')} · 用户 ${esc(s.login_name??'未提供')}</p><pre>${esc(s.sql_text??'未取得 SQL 文本')}</pre></section>`).join('')}</div></details>`).join(''):'<div class="empty">此筛选条件下没有已保存记录。请结合上方来源覆盖情况判断。</div>'}</div>`;
 },
 chart(points){
  if(!points.length)return '<p class="data-note">没有此时段的性能样本；原始性能样本保留 7 天，已归档的告警诊断快照随告警保留。</p>';
  const first=new Date(points[0].time).getTime(),span=Math.max(1,new Date(points.at(-1).time)-first),max=Math.max(1,...points.map(p=>p.writeMs??0));
  let previous=null;const segments=[];
  for(const p of points){if(p.writeMs===null){previous=null;continue}const next={x:20+(new Date(p.time)-first)/span*710,y:115-p.writeMs/max*90};if(previous)segments.push(`M${previous.x},${previous.y}L${next.x},${next.y}`);previous=next}
  return `<div class="diagnosis-chart"><p>区间平均写延迟（ms），峰值 ${esc(fmt(max===1&&!points.some(p=>p.writeMs)?0:Math.max(...points.map(p=>p.writeMs??0)),2))}。空缺不按 0 连接。</p><svg viewBox="0 0 750 150" role="img" aria-label="同期平均写延迟曲线"><path d="M20,115H730" stroke="#cad3dd"/><path d="${segments.join(' ')}" fill="none" stroke="#167d9d" stroke-width="2"/>${points.filter(p=>p.writeMs!==null).map(p=>`<circle cx="${20+(new Date(p.time)-first)/span*710}" cy="${115-p.writeMs/max*90}" r="3" fill="#167d9d"><title>${esc(date(p.time))} · 写 ${esc(fmt(p.writeMs,2))} ms · 未完成 I/O ${esc(p.pendingMs??'未知')} ms · 死锁增量 ${esc(p.deadlocks??'未知')}</title></circle>`).join('')}<text x="20" y="143">${esc(date(points[0].time))}</text><text x="730" y="143" text-anchor="end">${esc(date(points.at(-1).time))}</text></svg><label>定位采样点<select id="diagnosisPoint"><option value="">显示整个关联时段</option>${points.map(p=>`<option value="${esc(p.time)}" ${this.at===p.time?'selected':''}>${esc(date(p.time))} · 写 ${esc(p.writeMs===null?'未知':fmt(p.writeMs,2)+' ms')} · 死锁 ${esc(p.deadlocks??'未知')}</option>`).join('')}</select></label></div>`;
 }
};
document.addEventListener('click',event=>{
 if(event.target.closest('[data-diagnosis-open]')){DiagnosisUI.visible=true;DiagnosisUI.load(AlertUI.detail.incident.id)}
 if(event.target.closest('[data-diagnosis-back]')){DiagnosisUI.visible=false;render(true)}
 if(event.target.closest('[data-diagnosis-refresh]'))DiagnosisUI.load(AlertUI.detail.incident.id);
 if(event.target.closest('[data-diagnosis-filter]')){DiagnosisUI.source=document.querySelector('#diagnosisSource').value;DiagnosisUI.search=document.querySelector('#diagnosisSearch').value.trim();render(true)}
 if(event.target.closest('[data-diagnosis-reset-time]')){DiagnosisUI.at=null;render(true)}
});
document.addEventListener('change',event=>{if(event.target.id==='diagnosisPoint'){DiagnosisUI.at=event.target.value||null;render(true)}});
