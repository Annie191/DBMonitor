'use strict';
const AlertUI={
 tab:'history',meta:null,rules:null,channels:null,list:null,deliveryList:null,detail:null,error:'',notice:'',drafts:{},ruleDraft:null,seq:0,page:1,deliveryPage:1,
 filters:{range:'month',status:'',severity:'',target:'',rule:'',search:'',from:'',to:''},
 owns(page){return ['alertHistory','notifications'].includes(page)},
 dirty(){return Object.keys(this.drafts).length>0||this.ruleDraft!==null},
 clear(){DiagnosisUI.clear();this.drafts={};this.ruleDraft=null;this.channels=null;this.detail=null;this.list=null;this.meta=null;this.error='';this.notice='';this.seq++},
 async load(page,force=false){
  if(!this.owns(page)||(!force&&this.dirty()))return;
  const seq=++this.seq;
  try{
   const allowedTabs=[['history','alerts.read'],['rules','alerts.rules.manage'],['deliveries','notifications.manage']].filter(([,p])=>hasPermission(p)).map(([t])=>t);if(!allowedTabs.includes(this.tab))this.tab=allowedTabs[0]??'history';
   const [meta,rules,channels]=await Promise.all([hasPermission('alerts.read')?api('/api/alerts/overview'):Promise.resolve({retentionDays:90,configuredTargets:[],targets:[],counts:{}}),hasPermission('alerts.read')||hasPermission('alerts.rules.manage')?api('/api/alerts/rules'):Promise.resolve([]),hasPermission('notifications.manage')?api('/api/alerts/channels'):Promise.resolve([])]);
   let list=null,deliveries=null,detail=null;const detailId=this.detail?.incident.id;
   if(page==='alertHistory'&&this.tab==='history'){
    const f=this.filters,q=new URLSearchParams({status:f.status,severity:f.severity,target:f.target,rule:f.rule,search:f.search,page:String(this.page)}),now=new Date();
    if(f.range==='day'||f.range==='week')q.set('from',new Date(now-(f.range==='day'?1:7)*86400000).toISOString());
    if(f.range==='custom'){
     if(!f.from||!f.to)throw new Error('请选择开始和结束日期。');
     q.set('from',new Date(f.from+'T00:00:00+08:00').toISOString());q.set('to',new Date(new Date(f.to+'T00:00:00+08:00').getTime()+86400000).toISOString());
    }
    list=await api('/api/alerts?'+q);
   }
   if(page==='alertHistory'&&this.tab==='deliveries')deliveries=await api('/api/alerts/deliveries?page='+this.deliveryPage);
   if(detailId&&page==='alertHistory'&&this.tab==='history')detail=await api('/api/alerts/'+detailId);
   if(seq!==this.seq||page!==state.page)return;
   if(page==='notifications'&&hasPermission('notifications.manage')){const status=await api('/api/alerts/mail-status');if(seq!==this.seq||page!==state.page)return;MailUI.status=status;}
   this.meta=meta;this.rules=rules;this.channels=channels;if(list)this.list=list;if(deliveries)this.deliveryList=deliveries;if(detail&&this.detail?.incident.id===detailId)this.detail=detail;this.error='';render(true);
  }catch(error){if(seq===this.seq){this.error=error.message;render(true)}}
 },
 select(name,label,items,value){return `<label>${esc(label)}<select name="${name}">${items.map(([v,t])=>`<option value="${esc(v)}" ${v===value?'selected':''}>${esc(t)}</option>`).join('')}</select></label>`},
 field(name,label,value,type='text',extra=''){return `<label>${esc(label)}<input name="${name}" type="${type}" value="${esc(value??'')}" ${extra}></label>`},
 check(name,label,value){return `<label class="check-label"><input name="${name}" type="checkbox" ${value?'checked':''}>${esc(label)}</label>`},
 render(page){
  const notice=this.error?`<div class="alert-message error" role="alert">${esc(this.error)}</div>`:this.notice?`<div class="alert-message" role="status">${esc(this.notice)}</div>`:'';
  if(!this.meta)return notice+'<div class="card empty">正在读取告警模块…</div>';
  const engineBad=hasPermission('alerts.read')&&(this.meta.engineError||!this.meta.engineTick||(Date.now()-new Date(this.meta.engineTick)>60000));
  const engine=engineBad?`<div class="alert-message error">告警检测需要检查：${esc(this.meta.engineError||'尚未运行或检测心跳过期')}。以下为已保存记录。</div>`:'';
  if(page==='notifications')return notice+engine+this.configPage();
  const tabs=`<div class="alert-tabs" role="tablist">${[['history','告警记录'],['rules','告警规则'],['deliveries','通知记录']].map(([key,label])=>`<button data-alert-tab="${key}" class="${this.tab===key?'selected':''}" role="tab" aria-selected="${this.tab===key}">${label}</button>`).join('')}</div>`;
  return notice+engine+(this.tab==='rules'?this.rulePage():this.tab==='deliveries'?this.deliveryPageView():this.historyPage());
 },
 historyPage(){
  const f=this.filters,targets=new Map((this.meta.configuredTargets??[]).map(t=>[t.id,t.name]));for(const t of this.meta.targets??[])targets.set(t.target_id,t.target_name);
  const filters=`<form id="alertFilters" class="alert-filter">${this.select('range','时间范围',[['month','最近一个月'],['week','最近 7 天'],['day','最近 24 小时'],['custom','自定义日期']],f.range)}${this.select('status','状态',[['','全部状态'],['active','未恢复'],['resolved','已恢复']],f.status)}${this.select('severity','级别',[['','全部级别'],['critical','严重'],['warning','警告']],f.severity)}${this.select('target','实例 / 入口',[['','全部对象'],...targets],f.target)}${this.select('rule','规则',[['','全部规则'],...(this.rules??[]).map(r=>[r.id,r.name])],f.rule)}${this.field('search','关键词',f.search,'search','maxlength="100"')}${f.range==='custom'?this.field('from','开始日期（北京时间）',f.from,'date','required')+this.field('to','结束日期（含当天）',f.to,'date','required'):''}<button class="primary-button" type="submit">查询</button></form>`;
  const items=this.list?.items??[],counts=this.meta.counts;
  let html=`<div class="kpis">${kpi('当前未恢复',counts.active??0,'持续故障合并记录')}${kpi('当前严重',counts.critical??0,'按规则级别')}${kpi('本次查询',this.list?.total??'—','按故障存在时间与查询窗口重叠筛选')}${kpi('保留天数',90,'未恢复告警持续保留')}</div>`;
  html+=card('历史告警',`<div class="data-note">可用记录起点：${esc(date(this.meta.coverageStart))}。默认最近一个自然月；已有真实采样可补录，补录不发送通知。</div>${filters}`+table(['级别 / 状态','对象与规则','首次异常 / 触发','恢复时间','确认','详情'],items.map(r=>`<tr><td>${badge(r.severity==='critical'?'严重':'警告',r.severity==='critical'?'bad':'warn')}<span class="subtext">${r.resolved_at?'已恢复':'未恢复'}</span></td><td><strong>${esc(r.target_name)}</strong><span class="subtext">${esc(r.title)}${r.backfilled?' · 历史补录':''}</span></td><td>${esc(date(r.first_seen))}<span class="subtext">触发 ${esc(date(r.triggered_at))}</span></td><td>${r.resolved_at?esc(date(r.resolved_at)):'—'}</td><td>${r.ack_at?`已确认<span class="subtext">${esc(r.ack_by)}</span>`:'待确认'}</td><td><button data-alert-detail="${esc(r.id)}">查看</button></td></tr>`).join(''))+this.pager(this.page,this.list?.total??0,'history'));
  if(this.detail)html+=this.detailView();return html;
 },
 pager(page,total,kind){return `<div class="alert-pager"><span>共 ${fmt(total)} 条 · 第 ${page} 页 · 每页 50 条</span><button data-alert-page="${page-1}" data-kind="${kind}" ${page<=1?'disabled':''}>上一页</button><button data-alert-page="${page+1}" data-kind="${kind}" ${page*50>=total?'disabled':''}>下一页</button></div>`},
 detailView(){const d=this.detail,r=d.incident;if(DiagnosisUI.visible&&DiagnosisUI.id===r.id)return DiagnosisUI.drawer(d);return `<div class="incident-overlay" data-alert-overlay><aside class="incident-drawer" role="dialog" aria-modal="true" aria-labelledby="incidentDetailTitle" tabindex="-1"><header class="incident-header"><div><span class="eyebrow">ALERT DETAILS</span><h2 id="incidentDetailTitle">${esc(r.target_name)} · ${esc(r.title)}</h2></div><button data-alert-close>关闭详情</button></header><div class="incident-body"><div class="incident-summary">${badge(r.resolved_at?'已恢复':'未恢复',r.resolved_at?'good':'warn')}<p>${esc(r.detail)}</p><p class="muted">首次异常 ${esc(date(r.first_seen))}<br>触发 ${esc(date(r.triggered_at))} · 恢复 ${esc(date(r.resolved_at))}</p>${!r.ack_at&&hasPermission('alerts.ack',r.target_id)?`<button data-alert-ack="${esc(r.id)}">确认已知悉</button>`:''}<p class="small-note">确认只记录处理人，恢复状态由后续采样判断。</p></div>${hasPermission('monitor.context.read',r.target_id)?'<button class="primary-button" data-diagnosis-open>关联诊断 · 日志 / SQL / 性能</button>':''}<h3>SQL 与会话上下文</h3><p class="context-note">${esc(d.evidenceNote??'此记录未保存会话上下文。')}</p>${this.evidenceView(d.evidence??[])}<h3>告警时间线</h3>${table(['时间','事件','说明'],d.events.map(e=>`<tr><td>${esc(date(e.time))}</td><td>${esc({firing:'触发',resolved:'恢复',acknowledged:'人工确认'}[e.kind]??e.kind)}</td><td>${esc(e.detail)}</td></tr>`).join(''))}<h3>通知处理记录</h3>${this.deliveryTable(d.deliveries)}</div></aside></div>`},
 evidenceView(items){return items.map((e,ei)=>`<details class="context-event" ${ei===0?'open':''}><summary><strong>${esc(date(e.observedAt))}</strong><span>${esc({deadlock:'死锁事件',blocking:'阻塞现场',concurrent:'同期活动请求'}[e.kind]??e.kind)} · ${e.sessions.length} 个会话</span></summary><p class="context-note">${esc(e.summary)}</p>${e.sessions.map((s,si)=>{
  const value=k=>esc(s[k]??'未提供'),yes=k=>s[k]===true||s[k]==='true'||Number(s[k])===1;
  return `<section class="context-session"><div class="session-heading"><strong>会话 ${value('session_id')}</strong>${yes('is_victim')?badge('死锁受害者','bad'):e.kind==='deadlock'?badge('死锁参与者','warn'):yes('is_blocker')?badge('阻塞者','warn'):Number(s.blocking_session_id)>0?badge('被阻塞','warn'):''}<span>${value('database_name')} · 数据库 ID ${value('database_id')}</span></div><dl class="session-metadata">${[['客户端主机','host_name'],['客户端程序','program_name'],['登录用户','login_name'],['原始登录用户','original_login_name'],['客户端 IP','client_net_address'],['客户端进程 PID','host_process_id'],['状态','status'],['阻塞会话','blocking_session_id'],['等待类型','wait_type'],['等待毫秒','wait_time'],['锁资源','wait_resource'],['锁模式 / 隔离级别','lock_mode']].map(([label,key])=>`<div><dt>${label}</dt><dd>${value(key)}${key==='lock_mode'&&s.isolation_level?' / '+value('isolation_level'):''}</dd></div>`).join('')}</dl><div class="sql-heading"><strong>${s.sql_source==='last_batch'?'最近一批 SQL（休眠会话）':e.kind==='deadlock'?'死锁事件中的 SQL':'采样时正在执行的 SQL'}</strong>${s.sql_text?`<button data-sql-copy="${ei}:${si}">复制 SQL</button>`:''}</div><pre class="sql-evidence"><code>${esc(s.sql_text||'未取得 SQL 文本，可能已不可用、加密或来源未提供。')}</code></pre></section>`;
 }).join('')}</details>`).join('')},
 deliveryTable(items){return table(['通道 / 收件人','状态','尝试次数','创建 / 更新','结果代码'],items.map(d=>`<tr><td>${d.channel_id==='sms'?'短信':esc(d.channel_name||MailUI.name(this.channels?.find(c=>c.id===d.channel_id)??{id:d.channel_id}))}<span class="subtext">${esc(d.recipient||'未配置')}</span></td><td>${esc({queued:'排队中',sending:'发送中',submitted:'服务商已接受',failed:'失败',unknown:'结果未知',skipped:'已跳过'}[d.status]??d.status)}</td><td>${d.attempts}</td><td>${esc(date(d.created_at))}<span class="subtext">${esc(date(d.updated_at))}</span></td><td class="query-code">${esc(MailUI.describe(d.result_code))}<span class="subtext">${esc(d.provider_id??'')}</span>${d.status==='queued'?`<span class="subtext">下次尝试 ${esc(date(d.next_attempt))}</span>`:''}</td></tr>`).join(''))},
 deliveryPageView(){return card('通知处理记录','<div class="data-note">“服务商已接受”表示 SMTP / 网关接收成功，不代表收件箱或手机已送达。结果未知不会自动重发。明确的临时拒绝最多尝试 3 次；过期通知会跳过。</div>'+this.deliveryTable(this.deliveryList?.items??[])+this.pager(this.deliveryPage,this.deliveryList?.total??0,'deliveries'))},
 rulePage(){const rules=this.ruleDraft??this.rules??[];return card('告警触发与恢复规则',`<form id="alertRules"><div class="data-note">每次真实采样只计一次；缓存的状态/容量值不会重复计数，缺失数据不会被当作恢复。分层 Agent 性能采集目标 15 秒；单文件突增、I/O 等待与请求时长默认单次触发。请求时长和等待预警不代表应用已失败。连接 / AG 默认连续 2 次异常触发，锁等待默认一次。关闭规则后已有告警保留，不伪造恢复。修改参数将重置连续计数。</div>`+table(['规则 / 单位','启用','级别','阈值','异常次数','恢复次数','通知'],rules.map(r=>`<tr data-rule="${r.id}"><td><strong>${esc(r.name)}</strong><span class="subtext">${({mysql_replication:'复制线程停止或返回复制错误；与延迟规则独立',mysql_replication_lag:'有效复制延迟秒数 > 阈值；线程停止或延迟不可用时为未知',stale:'超过秒数；每 5 秒检查',blocking:'最大锁等待秒数',file_write_spike:'单文件区间平均写延迟 ms ≥ 阈值',file_read_spike:'单文件区间平均读延迟 ms ≥ 阈值',io_wait:'当前应用 I/O / 日志等待秒数',request_duration:'请求运行秒数（不代表已超时失败）',write_latency:'区间平均写延迟 ms',read_latency:'区间平均读延迟 ms',deadlock:'区间死锁次数 ≥ 阈值',long_io:'未完成 I/O 时长 ms ≥ 阈值',disk_space:'磁盘剩余百分比 ≤ 阈值',disk_critical:'磁盘剩余百分比 ≤ 阈值'}[r.id]??(r.id.startsWith('backup_')?'周期、宽限和作业在实例与数据库 → 备份监控配置':'固定状态判断，无数值阈值'))}</span></td><td><input name="enabled" type="checkbox" aria-label="启用 ${esc(r.name)}" ${r.enabled?'checked':''}></td><td><select name="severity" aria-label="级别 ${esc(r.name)}"><option value="critical" ${r.severity==='critical'?'selected':''}>严重</option><option value="warning" ${r.severity==='warning'?'selected':''}>警告</option></select></td><td><input name="threshold" type="number" min="${r.id==='stale'?120:0}" max="${r.id.startsWith('disk_')?100:86400}" step="0.1" value="${r.threshold}" ${!['mysql_replication_lag','stale','blocking','write_latency','read_latency','file_write_spike','file_read_spike','io_wait','request_duration','deadlock','long_io','disk_space','disk_critical'].includes(r.id)?'disabled':''} aria-label="阈值 ${esc(r.name)}"></td><td><input name="triggerSamples" type="number" min="1" max="10" value="${r.triggerSamples}" ${r.id==='stale'?'disabled':''} aria-label="异常次数 ${esc(r.name)}"></td><td><input name="recoverySamples" type="number" min="1" max="10" value="${r.recoverySamples}" ${r.id==='stale'?'disabled':''} aria-label="恢复次数 ${esc(r.name)}"></td><td><input name="notify" type="checkbox" aria-label="通知 ${esc(r.name)}" ${r.notify?'checked':''}></td></tr>`).join(''))+'<div class="alert-actions"><button type="submit" class="primary-button">保存规则</button><button type="button" data-alert-discard="rules">撤销未保存修改</button></div></form>')},
 configPage(){
  return '<div class="callout">启用后仅发送新的触发 / 恢复事件；既有告警与历史补录不会补发。空密码表示保留原值，凭据加密存储。短信服务商尚未选定，当前提供标准 HTTPS 网关接口。</div><div class="notification-grid">'+(this.channels??[]).map(saved=>{
   const c=this.drafts[saved.id]??saved,email=c.id==='email';
   return card(email?'邮件告警 · SMTP':'短信告警 · HTTPS 网关',`<form class="channel-form" id="channel-${c.id}" data-channel="${c.id}"><div class="notification-fields">${this.check('enabled','启用自动通知',c.enabled)}${this.check('recovery','发送恢复通知',c.recovery)}${this.select('minimumSeverity','最低通知级别',[['warning','警告及严重'],['critical','仅严重']],c.minimumSeverity)}${email?this.field('host','SMTP 主机',c.host,'text','placeholder="smtp.example.com" maxlength="253"')+this.field('port','端口',c.port,'number','min="1" max="65535"')+this.select('tls','连接加密',[['starttls','STARTTLS · 常用 587'],['tls','TLS · 常用 465']],c.tls)+this.field('username','认证账户（匿名中继可留空）',c.username,'text','autocomplete="off" maxlength="254"')+this.field('from','发件人邮箱',c.from,'email','maxlength="254"'):this.field('gatewayUrl','HTTPS 网关地址',c.gatewayUrl,'url','placeholder="https://sms.example.com/api/send" maxlength="512"')+this.field('template','网关模板标识（可选）',c.template,'text','maxlength="100"')}<label>${email?'密码 / SMTP 授权码':'网关 Bearer 令牌'}<input name="secret" type="password" autocomplete="new-password" maxlength="4096" value="${esc(c.secret??'')}" placeholder="${saved.secretSet?'已保存；留空保持不变':'尚未设置'}"><small>${saved.secretSet?'已保存加密凭据':'尚未保存凭据'}</small></label>${this.check('clearSecret','清除已保存凭据',c.clearSecret)}<label class="full-width">${email?'收件人邮箱':'接收手机号（如 +8613800000000）'}<textarea name="recipients" rows="3" maxlength="5200" placeholder="每行一个，也可用逗号分隔">${esc(c.recipients.join('\n'))}</textarea><small>最多 20 个收件人；测试消息将发送到已保存的全部收件人。</small></label></div>${!email?'<p class="data-note">网关需负责对接服务商签名、模板与回执，并按通知编号去重。不能直接填入阿里云 / 腾讯云的原生 API 地址。</p>':'<p class="data-note">支持 SMTP 账号 / 授权码和 TLS。仅允许 OAuth 的邮箱需先配置允许 SMTP 中继的服务。</p>'}<div class="alert-actions"><button type="submit" class="primary-button">保存配置</button><button type="button" data-alert-test="${c.id}">向已保存收件人发送测试</button><button type="button" data-alert-discard="${c.id}">撤销修改</button></div></form>`)
  }).join('')+'</div>';
 },
 readChannel(form){const old=this.channels.find(c=>c.id===form.dataset.channel),f=form.elements;return {...old,enabled:f.enabled.checked,recovery:f.recovery.checked,minimumSeverity:f.minimumSeverity.value,host:f.host?.value.trim()??old.host,port:f.port?Number(f.port.value):old.port,tls:f.tls?.value??old.tls,username:f.username?.value.trim()??old.username,from:f.from?.value.trim()??old.from,gatewayUrl:f.gatewayUrl?.value.trim()??old.gatewayUrl,template:f.template?.value.trim()??old.template,secret:f.secret.value,clearSecret:f.clearSecret.checked,recipients:f.recipients.value.split(/[\n,;，；]/).map(v=>v.trim()).filter(Boolean)}},
 readRules(){return [...document.querySelectorAll('#alertRules [data-rule]')].map(row=>{const old=this.rules.find(r=>r.id===row.dataset.rule),value=name=>row.querySelector(`[name="${name}"]`);return {...old,enabled:value('enabled').checked,notify:value('notify').checked,severity:value('severity').value,threshold:Number(value('threshold').value),triggerSamples:Number(value('triggerSamples').value),recoverySamples:Number(value('recoverySamples').value)}})}
};
document.addEventListener('input',event=>{
 const channel=event.target.closest('.channel-form');if(channel)AlertUI.drafts[channel.dataset.channel]=AlertUI.readChannel(channel);
 if(event.target.closest('#alertRules'))AlertUI.ruleDraft=AlertUI.readRules();
 if(event.target.closest('#alertFilters'))AlertUI.filters[event.target.name]=event.target.value;
});
document.addEventListener('change',event=>{
 const channel=event.target.closest('.channel-form');if(channel)AlertUI.drafts[channel.dataset.channel]=AlertUI.readChannel(channel);
 if(event.target.closest('#alertRules'))AlertUI.ruleDraft=AlertUI.readRules();
 if(event.target.closest('#alertFilters')){AlertUI.filters[event.target.name]=event.target.value;if(event.target.name==='range')render(true)}
});
document.addEventListener('submit',async event=>{
 const form=event.target;if(!['alertFilters','alertRules'].includes(form.id)&&!form.matches('.channel-form'))return;event.preventDefault();
 const button=event.submitter;if(button)button.disabled=true;AlertUI.error='';AlertUI.notice='';
 try{
  if(form.id==='alertFilters'){AlertUI.page=1;AlertUI.detail=null;await AlertUI.load(state.page,true);return}
  if(form.id==='alertRules'){await api('/api/alerts/rules',AlertUI.readRules());AlertUI.ruleDraft=null;AlertUI.notice='规则已保存；连续采样计数已重置。'}
  else{const config=AlertUI.readChannel(form);await api('/api/alerts/channels',config);delete AlertUI.drafts[config.id];AlertUI.notice='通道配置已保存。启用设置仅影响之后的新告警事件。'}
  await AlertUI.load(state.page,true);
 }catch(error){AlertUI.error=error.message;render(true)}finally{if(button)button.disabled=false}
});
document.addEventListener('click',async event=>{
 const copy=event.target.closest('[data-sql-copy]');if(copy){const [ei,si]=copy.dataset.sqlCopy.split(':').map(Number);try{await navigator.clipboard.writeText(AlertUI.detail.evidence[ei].sessions[si].sql_text);copy.textContent='已复制'}catch{copy.textContent='请选中 SQL 文本复制'}return;}
 if(event.target.matches('[data-alert-overlay]')){AlertUI.detail=null;render(true);return;}
 const tab=event.target.closest('[data-alert-tab]'),detail=event.target.closest('[data-alert-detail]'),ack=event.target.closest('[data-alert-ack]'),test=event.target.closest('[data-alert-test]'),paging=event.target.closest('[data-alert-page]'),discard=event.target.closest('[data-alert-discard]');
 if(event.target.closest('[data-alert-close]')){AlertUI.detail=null;render(true);return}
 if(!tab&&!detail&&!ack&&!test&&!paging&&!discard)return;
 const button=tab??detail??ack??test??paging??discard;button.disabled=true;AlertUI.error='';AlertUI.notice='';
 try{
  if(tab){AlertUI.tab=tab.dataset.alertTab;AlertUI.detail=null;await AlertUI.load(state.page,true)}
  if(paging){if(paging.dataset.kind==='history')AlertUI.page=Number(paging.dataset.alertPage);else AlertUI.deliveryPage=Number(paging.dataset.alertPage);await AlertUI.load(state.page,true)}
  if(detail){DiagnosisUI.clear();AlertUI.detail=await api('/api/alerts/'+detail.dataset.alertDetail);render(true);document.querySelector('.incident-drawer')?.focus()}
  if(ack){await api('/api/alerts/'+ack.dataset.alertAck+'/ack',{});AlertUI.detail=await api('/api/alerts/'+ack.dataset.alertAck);AlertUI.notice='已记录确认；实际故障恢复仍由采样判断。';await AlertUI.load(state.page,true)}
  if(test){if(AlertUI.drafts[test.dataset.alertTest])throw new Error('请先保存此通道的修改，再发送测试。');const result=await api('/api/alerts/channels/'+test.dataset.alertTest+'/test',{});AlertUI.notice=`已为 ${result.queued} 个收件人排队发送测试，请到告警中心的通知记录查看结果。`;render(true)}
  if(discard){if(discard.dataset.alertDiscard==='rules')AlertUI.ruleDraft=null;else delete AlertUI.drafts[discard.dataset.alertDiscard];AlertUI.notice='未保存的修改已撤销。';render(true)}
 }catch(error){AlertUI.error=error.message;render(true)}finally{button.disabled=false}
});
document.addEventListener('keydown',event=>{
 if(!AlertUI.detail)return;
 if(event.key==='Escape'){AlertUI.detail=null;render(true);return;}
 if(event.key==='Tab'){const items=[...document.querySelectorAll('.incident-drawer button,.incident-drawer summary,.incident-drawer input,.incident-drawer select,.incident-drawer a')].filter(e=>e.getClientRects().length);const first=items[0],last=items.at(-1);if(event.shiftKey&&document.activeElement===first){event.preventDefault();last?.focus()}else if(!event.shiftKey&&document.activeElement===last){event.preventDefault();first?.focus()}}
});
