'use strict';
const MailUI={
 selected:'email',status:null,busy:false,folds:{},
 presets:{custom:['其他 SMTP','smtp','',587,'starttls','password'],exchange:['本地 Exchange','smtp','',25,'starttls','none'],netease_business:['网易企业邮箱','smtp','smtp.qiye.163.com',465,'tls','password'],netease_163:['网易 163','smtp','smtp.163.com',465,'tls','password'],netease_126:['网易 126','smtp','smtp.126.com',465,'tls','password'],m365:['M365 · Graph（推荐）','graph','',587,'starttls','none'],m365_smtp:['M365 · SMTP OAuth','smtp-oauth','smtp.office365.com',587,'starttls','none']},
 errors:{channel_disabled:'通道未启用',configuration_valid:'配置检查通过',dns_resolved:'地址解析成功',tcp_connected:'目标端口连接成功',oauth_token_acquired:'已取得应用令牌',graph_https_reachable:'Graph HTTPS 可达，发件权限仍需测试',tls_smtp_connected:'已建立加密 SMTP 连接',smtp_oauth_authenticated:'SMTP OAuth 认证成功',relay_no_credentials:'按受限中继连接；未提交账号',smtp_authenticated:'SMTP 认证成功',configuration_invalid:'配置不完整或格式无效',dns_failed:'DNS 解析失败',tcp_failed:'目标端口无法连接',tls_validation_failed:'TLS 证书校验失败，请检查主机名和信任 CA',smtp_authentication_failed:'SMTP 认证失败，请核对授权码、账号及 SMTP AUTH 策略',smtp_required_capability_missing:'服务器未提供所需的 TLS / 认证能力',oauth_credentials_or_tenant_invalid:'租户、应用或凭据无效，请核对证书/密钥及有效期',oauth_certificate_expired:'应用证书已到期或尚未生效',oauth_certificate_invalid:'应用证书或私钥无效',graph_sender_permission_denied:'Graph 发件权限不足，请核对指定邮箱的应用权限范围',graph_rate_limited:'Graph 限流，按 Retry-After 延后重试',oauth_service_unavailable:'身份服务限流或暂时不可用',graph_accepted:'Graph 已接受，最终投递需在邮件系统核查',smtp_accepted:'SMTP 已接受，最终投递需在邮件系统核查',channel_configuration_changed:'配置已修改，旧配置下排队的通知已跳过',local_rate_limit:'达到本地限速，等待下一次发送',send_result_unknown:'提交后连接异常，结果未知；不自动重发',notification_expired:'通知超过有效期，已跳过'},
 name(c){return c.name||(c.id==='email'?'默认邮件':c.id)},
 describe(code){return this.errors[code]??code??'—'},
 read(form){
  const old=AlertUI.drafts[form.dataset.mail]??AlertUI.channels.find(c=>c.id===form.dataset.mail),c={...old},f=form.elements;
  for(const k of ['name','preset','provider','authMode','host','tls','username','from','displayName','portalUrl','cloud','tenantId','clientId','credentialType','caPem','proxyUrl','secret','certificatePassword'])if(f[k])c[k]=f[k].value;
  for(const k of ['port','ratePerMinute','expiryMinutes'])if(f[k])c[k]=Number(f[k].value);
  for(const k of ['enabled','recovery','clearSecret','clearCertificate'])if(f[k])c[k]=f[k].checked;
  if(f.minimumSeverity)c.minimumSeverity=f.minimumSeverity.value;
  if(f.recipients)c.recipients=f.recipients.value.split(/[\n,;，；]/).map(v=>v.trim()).filter(Boolean);
  for(const k of ['targetIds','environments'])if(f[k])c[k]=[...f[k].selectedOptions].map(o=>o.value);
  if(f.secretExpiresAt)c.secretExpiresAt=f.secretExpiresAt.value?new Date(f.secretExpiresAt.value+'Z').toISOString():null;
  return c;
 },
 render(){
  const profiles=(AlertUI.channels??[]).filter(c=>c.id!=='sms');if(!profiles.some(c=>c.id===this.selected))this.selected=profiles[0]?.id??'email';
  const saved=profiles.find(c=>c.id===this.selected);if(!saved)return '<div class="card empty">正在读取邮件配置…</div>';
  const c=AlertUI.drafts[saved.id]??saved,oauth=c.provider==='graph'||c.provider==='smtp-oauth';
  const field=(...args)=>AlertUI.field(...args),select=(...args)=>AlertUI.select(...args),check=(...args)=>AlertUI.check(...args);
  const group=(n,title,body,aside='')=>`<section class="mail-section" aria-labelledby="mail-section-${n}"><div class="mail-section-heading"><h3 id="mail-section-${n}"><span class="mail-step">${n}</span>${title}</h3>${aside}</div>${body}</section>`;
  const grid=body=>`<div class="mail-grid">${body}</div>`;
  const fold=(key,title,note,body)=>`<details class="mail-fold" data-mail-fold="${key}" ${this.folds[c.id+':'+key]?'open':''}><summary>${title}<span>${esc(note)}</span></summary><div class="mail-fold-body">${body}</div></details>`;
  let html=`<section class="card wide mail-editor"><div class="mail-toolbar"><label>邮件配置<select id="mailProfile">${profiles.map(p=>`<option value="${esc(p.id)}" ${p.id===c.id?'selected':''}>${esc(this.name(p))} · ${p.enabled?'已启用':'未启用'}</option>`).join('')}</select></label><button data-mail-add>新增配置</button><span class="mail-toolbar-note">保存不会发信；测试前会确认收件人</span></div><form class="mail-form" data-mail="${esc(c.id)}">`;
  html+=group('01','基本信息',`<div class="mail-grid mail-grid-two">${field('name','配置名称',c.name||'默认邮件','text','maxlength="80"')}${select('preset','邮箱服务类型',Object.entries(this.presets).map(([k,v])=>[k,v[0]]),c.preset??'custom')}</div>`);
  let auth='';
  if(oauth){
   auth=select('cloud','M365 云环境',[['global','全球版'],['china','世纪互联中国版（Graph）']],c.cloud)+field('tenantId','租户 ID',c.tenantId,'text','maxlength="36"')+field('clientId','应用 ID',c.clientId,'text','maxlength="36"')+select('credentialType','应用凭据',[['certificate','应用证书（推荐）'],['secret','客户端密钥']],c.credentialType);
   if(c.credentialType==='certificate')auth+=`<div class="mail-credential"><label>应用证书 PFX / P12<input type="file" data-mail-cert accept=".pfx,.p12"><small>${c.certificateBase64?'已选择新证书，待保存':saved.certificateSet?'已有证书，留空保留':'尚未配置'} · 最大 48 KiB，需含 RSA 私钥</small></label>${check('clearCertificate','清除已保存证书',c.clearCertificate)}</div>`+field('certificatePassword','新证书文件密码',c.certificatePassword??'','password','autocomplete="new-password"');
   else auth+=this.secret(c,saved,'应用客户端密钥')+field('secretExpiresAt','密钥到期时间（UTC）',c.secretExpiresAt?.slice(0,16)??'','datetime-local','title="由管理员填写密钥的实际到期时间"');
  }else auth=field('host','SMTP 主机',c.host,'text','placeholder="smtp.example.com" maxlength="253"')+field('port','端口',c.port,'number','min="1" max="65535"')+select('tls','传输加密',[['starttls','STARTTLS · 587 / 25'],['tls','连接即 TLS · 465']],c.tls)+select('authMode','身份认证',[['auto','沿用原配置：按账号判断'],['password','账号＋密码 / 授权码'],['none','受限中继：免账号认证']],c.authMode)+field('username','SMTP 认证账号',c.username,'text','autocomplete="off" maxlength="254"')+this.secret(c,saved,'密码 / 客户端授权码');
  const expiry=oauth?(c.credentialType==='certificate'?saved.certificateExpiresAt:c.secretExpiresAt):null;
  const expiryNote=expiry?`<p class="mail-expiry ${new Date(expiry)-Date.now()<30*86400000?'warn':''}">${new Date(expiry)<=new Date()?'凭据已到期':new Date(expiry)-Date.now()<30*86400000?'凭据将在 30 天内到期':'凭据有效期'}：${esc(date(expiry))}${c.credentialType==='certificate'?' · 指纹 '+esc(saved.certificateThumbprint??''):''}</p>`:'';
  const help=oauth?'应用需获准使用指定发件邮箱；Graph 与 SMTP OAuth 权限不同。SMTP OAuth 仅支持全球版。':c.authMode==='none'?'接收连接器须限制监控服务器的出口 IP、发件人和收件人范围；仍使用 TLS。':'优先使用客户端授权码；更改 SMTP 主机或账号后需重填凭据。发件人不同需相应权限。';
  const advanced=(oauth?field('proxyUrl','HTTPS 出站代理（HTTP CONNECT）',c.proxyUrl,'text','placeholder="http://proxy.example.local:8080" maxlength="512"'):'')+`<label class="mail-full">信任 CA 证书（PEM）<textarea name="caPem" rows="3" maxlength="16384" placeholder="粘贴客户私有 CA 证书">${esc(c.caPem??'')}</textarea><small>不包含私钥，仍校验服务器主机名。${oauth?'代理仅用于 HTTPS，SMTP 直连。':''}</small></label>`;
  html+=group('02','服务认证',grid(auth)+expiryNote+`<p class="mail-hint">${help}</p>`+fold('advanced','高级连接设置',`${c.proxyUrl?'代理已配置 · ':''}${c.caPem?'私有 CA 已配置':oauth?'代理 / 私有 CA（可选）':'私有 CA（可选）'}`,grid(advanced)));
  html+=group('03','收发件设置',grid(field('from','发件人邮箱',c.from,'email','maxlength="254"')+field('displayName','显示名称',c.displayName??'DB Monitor','text','maxlength="100"')+field('portalUrl','邮件中的 Portal 链接（可选）',c.portalUrl??'','url','placeholder="https://monitor.example.com:8443/" maxlength="512"'))+`<label class="mail-recipient">收件人或邮件组<textarea name="recipients" rows="2" maxlength="5200" placeholder="每行一个邮箱，也可用逗号分隔">${esc(c.recipients.join('\n'))}</textarea><small>最多 20 个；测试发送至已保存的全部收件人。</small></label>`);
  const targets=state.data?.expectedTargets??[],environments=[...new Set(targets.map(t=>t.environment).filter(Boolean))];
  const multi=(key,label,options,values)=>`<label>${label}<select name="${key}" multiple size="4">${[...options,...(values??[]).filter(v=>!options.some(o=>o[0]===v)).map(v=>[v,v+'（当前清单外）'])].map(([id,label])=>`<option value="${esc(id)}" ${(values??[]).includes(id)?'selected':''}>${esc(label)}</option>`).join('')}</select><small>不选表示全部；Ctrl 多选 / 取消。</small></label>`;
  const scopes=`<div class="mail-grid mail-grid-two">${multi('environments','环境范围',environments.map(e=>[e,e]),c.environments)}${multi('targetIds','实例 / Listener 范围',targets.map(t=>[t.id,t.name]),c.targetIds)}</div><p class="mail-hint">环境与实例条件同时生效；多个已启用配置范围重叠时，会分别发送。</p>`;
  html+=group('04','告警策略',grid(select('minimumSeverity','最低通知级别',[['warning','警告及严重'],['critical','仅严重']],c.minimumSeverity)+field('ratePerMinute','每分钟最多发送（条）',c.ratePerMinute??30,'number','min="1" max="120"')+field('expiryMinutes','通知有效期（分钟）',c.expiryMinutes??15,'number','min="1" max="1440"'))+fold('scope','通知范围',`${c.environments?.length?'已选 '+c.environments.length+' 个环境':'全部环境'} / ${c.targetIds?.length?'已选 '+c.targetIds.length+' 个对象':'全部实例'}`,scopes),`<div class="mail-inline-options">${check('enabled','启用自动通知',c.enabled)}${check('recovery','发送恢复通知',c.recovery)}</div>`);
  html+=`<div class="alert-actions mail-actions"><button type="submit" class="primary-button" ${this.busy?'disabled':''}>保存配置</button><button type="button" data-mail-probe ${this.busy?'disabled':''}>检查连接（不发邮件）</button><button type="button" data-mail-test ${this.busy?'disabled':''}>发送测试邮件</button><button type="button" data-mail-discard>放弃修改</button>${c.id!=='email'?'<button type="button" data-mail-delete>删除配置</button>':''}</div></form></section>`;
  const report=this.status?.probes?.find(p=>p.channelId===c.id),last=this.status?.recent?.find(p=>p.channel_id===c.id);
  const statuses={queued:'排队中',sending:'发送中',submitted:'服务商已接受',failed:'失败',unknown:'结果未知',skipped:'已跳过'};
  html+=`<section class="card wide mail-diagnostics"><div class="card-head"><h2>连接诊断与最近通知</h2></div><div class="mail-diagnostic-body">${report?`<p>检查时间 ${esc(date(report.at))} · ${report.version===saved.version?'当前配置':'旧配置，请重新检查'}</p>`+table(['阶段','结果'],report.steps.map(s=>`<tr><td>${esc({configuration:'配置',dns:'DNS',tcp:'TCP',tls_smtp:'TLS / SMTP',authentication:'SMTP 认证',oauth_https:'M365 令牌与 HTTPS',graph_https:'Graph HTTPS'}[s.stage]??s.stage)}</td><td>${badge(s.status==='ok'?'通过':'失败',s.status==='ok'?'ok':'bad')} ${esc(this.describe(s.code))}</td></tr>`).join(''))+`<p>${esc(report.note)}</p>`:'<p>尚未检查连接。检查不会发信；实际发件权限需通过测试邮件确认。</p>'}${last?`<p>最近通知：${esc(date(last.updated_at))} · ${esc(statuses[last.status]??last.status)} · ${esc(this.describe(last.result_code))}</p>`:''}</div></section>`;
  return html;
 },
 secret(c,saved,label){return `<div class="mail-credential">${AlertUI.field('secret',label,c.secret??'','password',`autocomplete="new-password" maxlength="4096" placeholder="${saved.secretSet?'已保存，留空保留':'尚未配置'}"`)}${AlertUI.check('clearSecret','清除已保存凭据',c.clearSecret)}</div>`},
 async reload(){this.status=await api('/api/alerts/mail-status');await AlertUI.load(state.page,true)}
};
const originalConfigPage=AlertUI.configPage;
AlertUI.configPage=function(){return '<div class="mail-layout">'+MailUI.render()+`<details class="mail-other" data-mail-fold="sms" ${MailUI.folds['shared:sms']?'open':''}><summary>短信通知配置<span>按需展开</span></summary>${originalConfigPage.call({...this,channels:(this.channels??[]).filter(c=>c.id==='sms')})}</details></div>`};
const originalClear=AlertUI.clear;AlertUI.clear=function(){MailUI.selected='email';MailUI.status=null;MailUI.busy=false;MailUI.folds={};originalClear.call(this)};
document.addEventListener('toggle',e=>{if(e.target.matches('[data-mail-fold]')&&e.target.isConnected){const key=e.target.dataset.mailFold,id=e.target.closest('.mail-form')?.dataset.mail??'shared';MailUI.folds[id+':'+key]=e.target.open;}},true);

document.addEventListener('input',e=>{const form=e.target.closest('.mail-form');if(form&&!e.target.matches('[data-mail-cert]'))AlertUI.drafts[form.dataset.mail]=MailUI.read(form)});
document.addEventListener('change',async e=>{
 if(e.target.id==='mailProfile'){MailUI.selected=e.target.value;render(true);return;}
 const form=e.target.closest('.mail-form');if(!form)return;
 let c=MailUI.read(form);AlertUI.drafts[c.id]=c;
 if(e.target.matches('[data-mail-cert]')){
  const file=e.target.files[0];if(!file)return;
  if(file.size>49152){AlertUI.error='PFX 文件最大 48 KiB。';render(true);return;}
  try{const bytes=new Uint8Array(await file.arrayBuffer());let text='';for(const b of bytes)text+=String.fromCharCode(b);if(AlertUI.drafts[c.id])AlertUI.drafts[c.id]={...AlertUI.drafts[c.id],certificateBase64:btoa(text),clearCertificate:false};render(true)}catch{AlertUI.error='无法读取证书文件。';render(true)}return;
 }
 if(e.target.name==='preset'){
  const p=MailUI.presets[c.preset];c={...c,provider:p[1],host:p[2],port:p[3],tls:p[4],authMode:p[5],secret:'',certificateBase64:null,certificatePassword:''};AlertUI.drafts[c.id]=c;
 }
 if(['preset','credentialType','cloud','authMode'].includes(e.target.name))render(true);
});
document.addEventListener('submit',async e=>{
 if(!e.target.matches('.mail-form'))return;e.preventDefault();if(MailUI.busy)return;
 const c=MailUI.read(e.target);AlertUI.drafts[c.id]=c;MailUI.busy=true;AlertUI.error='';
 try{await api('/api/alerts/channels',c);delete AlertUI.drafts[c.id];AlertUI.notice='邮件配置已保存；不会补发历史告警。旧配置下排队的通知在发送前检查版本。';await MailUI.reload()}
 catch(err){AlertUI.error=err.message}finally{MailUI.busy=false;render(true)}
});
document.addEventListener('click',async e=>{
 const b=e.target.closest('[data-mail-add],[data-mail-probe],[data-mail-test],[data-mail-discard],[data-mail-delete]');if(!b||MailUI.busy)return;
 const id=MailUI.selected,c=AlertUI.channels?.find(c=>c.id===id);AlertUI.error='';AlertUI.notice='';
 if(b.hasAttribute('data-mail-discard')){delete AlertUI.drafts[id];render(true);return;}
 if(!b.hasAttribute('data-mail-add')&&AlertUI.drafts[id]){AlertUI.error='请先保存或放弃当前配置的修改。';render(true);return;}
 if(b.hasAttribute('data-mail-test')&&!confirm('将发送真实测试邮件到：\n'+c.recipients.join('\n')+'\n是否发送？'))return;
 if(b.hasAttribute('data-mail-delete')&&!confirm('删除“'+MailUI.name(c)+'”？排队任务将跳过，已发送通知历史保留。'))return;
 MailUI.busy=true;b.disabled=true;
 try{
  if(b.hasAttribute('data-mail-add')){const created=await api('/api/alerts/mail-channels',{});MailUI.selected=created.id;}
  if(b.hasAttribute('data-mail-probe')){const r=await api('/api/alerts/channels/'+id+'/probe',{}, {timeoutMs:45000});AlertUI.notice=r.success?'连接与认证检查通过；未发送邮件，发件权限仍需测试确认。':'连接检查未通过，请查看下方具体阶段。';}
  if(b.hasAttribute('data-mail-test')){const r=await api('/api/alerts/channels/'+id+'/test',{});AlertUI.notice=`已为 ${r.queued} 个收件人提交测试，请到通知记录查看结果。`;}
  if(b.hasAttribute('data-mail-delete')){await api('/api/alerts/channels/'+id+'/delete',{version:c.version});MailUI.selected='email';}
  await MailUI.reload();
 }catch(err){AlertUI.error=err.message}finally{MailUI.busy=false;render(true)}
});
