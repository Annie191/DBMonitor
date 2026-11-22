'use strict';
const BackupUI={
 data:null,history:null,draft:null,request:null,error:null,notice:null,days:30,page:1,
 clear(){this.request?.controller.abort();this.data=this.history=this.draft=this.request=this.error=this.notice=null;this.page=1},
 hold(){return state.page==='backups'&&document.activeElement?.closest('#backupPolicy')!=null},
 async load(force=false){
  if(state.page!=='backups'||!state.target){this.request?.controller.abort();this.request=null;return;}
  const key=JSON.stringify([state.userId,state.target,this.days,this.page]);if(!force&&this.request?.key===key)return;
  this.request?.controller.abort();const request={key,controller:new AbortController()},target=state.target;this.request=request;
  try{
   const [data,history]=await Promise.all([api('/api/backups?target='+encodeURIComponent(target),null,{signal:request.controller.signal}),api(`/api/backups/history?target=${encodeURIComponent(target)}&days=${this.days}&page=${this.page}`,null,{signal:request.controller.signal})]);
   if(this.request!==request||state.page!=='backups'||state.target!==target)return;
   if(this.data?.targetId!==target)this.draft=null;this.data=data;this.history=history;this.error=null;render();
  }catch(e){if(this.request===request&&!request.controller.signal.aborted){this.error=e.message;render();}}
  finally{if(this.request===request)this.request=null}
 },
 status(value){const states={ok:['按期','ok'],overdue:['已超期','bad'],missing:['无成功记录','bad'],unknown:['覆盖不足 / 未知','unknown'],not_applicable:['不适用','unknown'],disabled:['未启用检查','unknown']};return badge(...(states[value]??['未知','unknown']))},
 age(value){return `${this.status(value.state)}<span class="subtext">${value.finishedLocal?esc(value.finishedLocal.replace('T',' ')):'未取得完成时间'}${value.copyOnly?' · Copy-only':''}${value.backupType==='D'?' · 由全量覆盖':''}</span><span class="subtext">${value.ageMinutes==null?'—':fmt(value.ageMinutes/60,1)+' 小时前'}${value.sourceTargetId&&value.sourceTargetId!==state.target?' · 来自 '+esc(instances().find(t=>t.id===value.sourceTargetId)?.name??value.sourceTargetId):''}</span>`},
 jobState(value){return badge(...({0:['失败','bad'],1:['成功','ok'],2:['重试','warn'],3:['取消','warn'],4:['执行中','warn']}[value]??['尚无结果','unknown']))},
 localDate(day,time){if(!day)return '—';const d=String(day).padStart(8,'0'),t=String(time??0).padStart(6,'0');return `${d.slice(0,4)}-${d.slice(4,6)}-${d.slice(6)} ${t.slice(0,2)}:${t.slice(2,4)}:${t.slice(4)}`},
 duration(value){if(value==null)return '—';const n=Number(value);return `${Math.floor(n/10000)}小时${Math.floor(n%10000/100)}分${n%100}秒`},
 render(){
  if(state.engine==='oracle'||state.engine==='mysql')return '<div class="card empty">当前备份监控支持 SQL Server；该数据库类型尚未接入。</div>';
  if(!instances().length)return '<div class="card empty">暂无可查看的 SQL Server 实例，请先接入实例并确认查看权限。</div>';
  const d=this.data?.targetId===state.target?this.data:null;
  const picker=`<select id="backupTarget" aria-label="备份监控实例">${instances().map(t=>`<option value="${esc(t.id)}" ${t.id===state.target?'selected':''}>${esc(t.name)}</option>`).join('')}</select>`;
  const head=card('数据库备份与 SQL Agent 作业','<div class="data-note">备份记录来自各实例 msdb；作业成功与实际备份是否按期分开检查。完成时间为 SQL Server 本地时间，不能替代恢复演练。</div>',picker);
  if(!d)return head+`<div class="card empty">${esc(this.error??'正在读取备份信息…')}</div>`;
  const p=this.draft??d.policy;
  const issues=d.databases.filter(b=>[b.full,b.differential,b.log].some(a=>a.bad===true)).length;
  let html=head+(this.error?`<div class="callout" role="alert">${esc(this.error)}；当前保留上次显示。</div>`:'')+(this.notice?`<div class="callout">${esc(this.notice)}</div>`:'');
  if(d.policyNeedsReview)html+='<div class="callout">实例连接地址已变化，原备份策略已暂停应用；管理员需核对并重新保存策略。</div>';
  html+=`<div class="kpis">${kpi('数据库',d.databases.length,'不含 tempdb 与数据库快照')}${kpi('备份需关注',issues,'按已启用计划及宽限判断',issues?'orange':'')}${kpi('正在执行备份',d.running.length,'来自 SQL 实例当前请求')}${kpi('SQL Agent',d.agentRunning===null?'未知':d.agentRunning?'运行中':'未运行','需 msdb 及服务状态读取权限')}</div>`;
  const names={backup_inventory:'最近成功备份',backup_history:'最近完成记录',backup_jobs:'SQL Agent 作业',backup_running:'运行中备份'};
  html+=card('采集覆盖',`<div class="backup-coverage">${d.coverage.map(c=>`<div><strong>${names[c.name]}</strong>${badge(c.status==='ok'?'已采集':c.status==='not_collected'?'尚未采集':c.status==='permission_denied'?'权限不足':c.status==='stale'?'数据过期':c.status,c.status==='ok'?'ok':'unknown')}<span class="subtext">${esc(date(c.observedAt))}</span></div>`).join('')}</div><div class="data-note">备份和作业历史随状态层采集（默认 60 秒），当前备份请求随性能层采集（15 秒）。${d.scopeLimited?'当前账号仅汇总有权查看的副本，覆盖不足时不判断为没有备份。':''}尚未采集时，请核对 Agent 版本和连接；旧版 Agent 需要升级。历史已清理、未接入副本、权限不足和截断均不能解释为正常。</div>`);
  html+=card('数据库备份计划与最近结果',table(['数据库','恢复模式 / AG','全量备份','差异备份','事务日志备份'],d.databases.map(b=>`<tr><td><strong>${esc(b.name)}</strong><span class="subtext">${b.monitored?'已纳入检查':'未纳入检查'}</span></td><td>${esc(b.recoveryModel)}<span class="subtext">${b.agDatabaseId?'AG · '+(b.coverageComplete?'副本覆盖完整':'副本覆盖不完整'):'独立数据库'}</span></td><td>${this.age(b.full)}</td><td>${this.age(b.differential)}</td><td>${this.age(b.log)}</td></tr>`).join(''))+'<div class="data-note">常规全量备份可满足当天的差异备份时效，标记为“由全量覆盖”；Copy-only 全量不替代差异备份检查。Copy-only 日志不重置常规日志备份周期。SIMPLE 数据库不检查日志备份，master 不检查差异备份。</div>');
  html+=card('正在执行的备份',table(['数据库 / 会话','命令 / 状态','进度','运行时长','预计剩余','当前等待'],d.running.map(r=>`<tr><td>${esc(r.database_name)}<span class="subtext">会话 ${esc(r.session_id)}</span></td><td>${esc(r.command)}<span class="subtext">${esc(r.status)}</span></td><td>${fmt(r.percent_complete,1)}%</td><td>${fmt(r.total_elapsed_time/60000,1)} 分钟</td><td>${r.estimated_completion_time>0?fmt(r.estimated_completion_time/60000,1)+' 分钟':'未知'}</td><td>${esc(r.wait_type??'—')}<span class="subtext">${fmt(r.wait_time)} ms</span></td></tr>`).join('')));
  const jobs=d.jobs.filter(j=>p.jobIds.includes(j.job_id)||Number(j.is_candidate)===1);
  html+=card('备份作业',table(['作业','纳入告警','最近结果','开始时间 / 耗时','当前状态','计划下次执行'],jobs.map(j=>`<tr><td>${esc(j.job_name)}<span class="subtext">${j.enabled?'已启用':'已禁用'}</span></td><td>${p.jobIds.includes(j.job_id)?'已选择':'疑似备份作业，待选择'}</td><td>${this.jobState(j.last_run_status)}<span class="subtext">SQL 消息号 ${esc(j.sql_message_id??'—')}</span></td><td>${esc(this.localDate(j.last_run_date,j.last_run_time))}<span class="subtext">${this.duration(j.last_run_duration)}</span></td><td>${j.is_running?'运行中 · '+fmt(j.running_seconds/60,1)+' 分钟':'未运行'}</td><td>${esc(this.localDate(j.next_run_date,j.next_run_time))}</td></tr>`).join(''))+'<div class="data-note">名称或步骤识别仅用于推荐；管理员需在策略中选择实际备份作业。SSIS、维护计划、PowerShell 等作业可从全部作业列表手工选择。下次运行时间由 SQL Agent 缓存提供，可能延迟约 20 分钟。</div>');
  if(d.canManage)html+=this.settings(p,d.jobs);
  else html+='<div class="callout">只有具有告警规则管理权限的管理员可以修改备份策略。</div>';
  html+=card('最近完成的数据库备份',this.historyTable(['数据库','类型','完成时间（SQL 本地）','时长','原始 / 压缩大小','记录标记'],d.recentBackups.map(b=>`<tr><td>${esc(b.database_name)}</td><td>${({D:'全量',I:'差异',L:'日志'}[b.backup_type]??esc(b.backup_type))}</td><td>${esc(b.finished_local?.replace('T',' ')??'—')}</td><td>${fmt(b.duration_seconds)} 秒</td><td>${fmt(b.backup_size/1048576,1)} / ${fmt(b.compressed_backup_size/1048576,1)} MiB</td><td>${b.is_damaged?'损坏标记':b.is_copy_only?'Copy-only':'常规'}${b.has_backup_checksums?' · 有校验和':''}</td></tr>`).join(''))+'<div class="data-note">最近 30 天最多 100 条完成记录；清理历史后不能据此证明文件不存在。此处不检查备份文件可达性或实际恢复能力。</div>');
  const h=this.history?.targetId===state.target?this.history:null;
  html+=card('已保存的作业运行历史',this.historyTable(['作业','结果','执行日期 / 时间（SQL 本地）','耗时','SQL 消息号'],(h?.items??[]).map(i=>{const r=i.data;return `<tr><td>${esc(r.job_name)}</td><td>${this.jobState(r.run_status)}</td><td>${esc(this.localDate(r.run_date,r.run_time))}</td><td>${this.duration(r.run_duration)}</td><td>${esc(r.sql_message_id??'—')}</td></tr>`}).join(''))+`<div class="backup-history-actions"><button data-backup-prev ${this.page<=1?'disabled':''}>上一页</button><span>第 ${h?.page??this.page} 页 · 共 ${h?.total??0} 条，每页最多 50 条</span><button data-backup-next ${!h||h.page*h.pageSize>=h.total?'disabled':''}>下一页</button></div><div class="data-note">按 Portal 接收时间查询，默认最近 30 天，最多保留 90 天 / 100,000 条。按已保存策略中的作业筛选后分页；首次接入仅能补入 msdb 当前保留的有限记录。${d.jobHistoryLimited?'本次作业历史达到 200 条上限，可能存在未采集的较早运行；作业最新状态仍独立检查。':''}</div>`,`<select id="backupDays" aria-label="备份作业历史范围">${[7,30,90].map(n=>`<option value="${n}" ${n===this.days?'selected':''}>最近 ${n} 天</option>`).join('')}</select>`);
  return html;
 },
 historyTable(heads,rows){return '<div class="backup-history-table">'+table(heads,rows)+'</div>'},
 settings(p,jobs){
  jobs=[...jobs,...p.jobIds.filter(id=>!jobs.some(j=>j.job_id===id)).map(id=>({job_id:id,job_name:'未在本次清单中找到的已选作业：'+id}))];
  const field=(key,label,unit)=>`<label>${label}<span><input name="${key}" type="number" min="0" max="8760" step="0.1" required value="${p[key]}"> ${unit}</span></label>`;
  return card('备份监控策略',`<details class="backup-policy-details" ${this.draft?'open':''}><summary>配置备份周期、宽限时间和作业</summary><form id="backupPolicy"><div class="backup-policy-grid"><label><input type="checkbox" name="enabled" ${p.enabled?'checked':''}>启用本实例备份告警</label><label><input type="checkbox" name="includeSystemDatabases" ${p.includeSystemDatabases?'checked':''}>包含系统数据库</label>${field('fullHours','全量备份周期','小时')}${field('fullGraceHours','全量宽限','小时')}${field('diffHours','差异备份周期','小时')}${field('diffGraceHours','差异宽限','小时')}${field('logMinutes','日志备份周期','分钟')}${field('logGraceMinutes','日志宽限','分钟')}${field('maxRunMinutes','运行过久阈值','分钟')}</div><label>排除数据库（每行一个）<textarea name="excludedDatabases" rows="3" maxlength="13000">${esc(p.excludedDatabases.join('\n'))}</textarea></label><fieldset><legend>选择需要监控的备份作业</legend><div class="backup-job-picks">${jobs.map(j=>`<label><input name="job" type="checkbox" value="${esc(j.job_id)}" ${p.jobIds.includes(j.job_id)?'checked':''}>${esc(j.job_name)}${Number(j.is_candidate)===1?' · 疑似备份':''}</label>`).join('')||'<p>尚未取得作业清单，请先确认 Agent 和 msdb 权限。</p>'}</div></fieldset><div class="data-note">预置全量 168 小时＋24 小时宽限、差异 24＋2 小时、日志 30＋30 分钟。周期设为 0 可关闭该类型检查。策略默认未启用，保存前核对作业和排除数据库；邮件/短信沿用告警中心通道。AG 建议选择一个实例维护计划，其他副本补充备份证据。</div><div class="alert-actions"><button type="submit" class="primary-button">保存策略</button><button type="button" data-backup-discard>放弃修改</button></div></form></details>`);
 },
 readDraft(){const form=document.getElementById('backupPolicy');if(!form||!this.data)return;const p={...(this.draft??this.data.policy)};for(const key of ['fullHours','fullGraceHours','diffHours','diffGraceHours','logMinutes','logGraceMinutes','maxRunMinutes'])p[key]=Number(form.elements[key].value);for(const key of ['enabled','includeSystemDatabases'])p[key]=form.elements[key].checked;p.excludedDatabases=form.elements.excludedDatabases.value.split('\n').map(v=>v.trim()).filter(Boolean);p.jobIds=[...form.querySelectorAll('[name=job]:checked')].map(e=>e.value);this.draft=p}
};
document.addEventListener('input',e=>{if(e.target.closest('#backupPolicy'))BackupUI.readDraft()});
document.addEventListener('change',e=>{
 if(e.target.closest('#backupPolicy'))BackupUI.readDraft();
 if(e.target.id==='backupTarget'){BackupUI.clear();state.target=e.target.value;render();BackupUI.load()}
 if(e.target.id==='backupDays'){BackupUI.days=Number(e.target.value);BackupUI.page=1;BackupUI.load()}
});
document.addEventListener('click',e=>{
 if(e.target.closest('[data-backup-discard]')){BackupUI.draft=null;document.activeElement?.blur();render(true)}
 if(e.target.closest('[data-backup-prev]')){BackupUI.page=Math.max(1,BackupUI.page-1);BackupUI.load()}
 if(e.target.closest('[data-backup-next]')){BackupUI.page++;BackupUI.load()}
});
document.addEventListener('submit',async e=>{
 if(e.target.id!=='backupPolicy')return;e.preventDefault();BackupUI.readDraft();const target=state.target,user=state.userId,button=e.target.querySelector('[type=submit]');button.disabled=true;
 try{await api('/api/backups/policy',BackupUI.draft);if(state.target!==target||state.userId!==user)return;BackupUI.draft=null;BackupUI.notice='策略已保存；已存在告警保留，关闭或排除不会伪造恢复。';document.activeElement?.blur();BackupUI.page=1;await BackupUI.load(true)}
 catch(err){if(state.target===target&&state.userId===user){BackupUI.error=err.message;document.activeElement?.blur();render(true)}}finally{if(button.isConnected)button.disabled=false}
});
