'use strict';
const MySqlUI=(()=>{
 const list=()=>targets().filter(t=>t.databaseType==='mysql');
 const yes=v=>v===true||v===1||v==='1'||v==='ON';
 function role(t){if(!queryOk(t,'mysql_replication')||!queryOk(t,'mysql_variables'))return '角色未知';const vars=rows(t,'mysql_variables')[0];return rows(t,'mysql_replication').length?'Replica':yes(vars?.read_only)?'只读实例（未配置副本通道）':'可写实例（未配置副本通道）';}
 function status(t){const channels=rows(t,'mysql_replication');if(state.error||!t.connected||age(t)>180||age(t)<-30||!queryOk(t,'mysql_replication'))return ['复制状态未知','unknown'];if(channels.some(r=>r.Replica_IO_Running!=null&&r.Replica_IO_Running!=='Yes'||r.Replica_SQL_Running!=null&&r.Replica_SQL_Running!=='Yes'||Number(r.Last_IO_Errno)>0||Number(r.Last_SQL_Errno)>0))return ['复制异常','bad'];if(channels.some(r=>r.Replica_IO_Running==null||r.Replica_SQL_Running==null||r.Seconds_Behind_Source==null))return ['复制观测不完整','unknown'];return channels.length?['复制线程运行','ok']:['未配置副本通道','ok'];}
 function objects(){return card('MySQL 实例',table(['实例 / 地址','状态','版本','角色','连接数 / 活动线程','运行时间'],list().map(t=>`<tr><td><button class="instance-link" data-target="${esc(t.id)}">${esc(t.name)}</button><span class="subtext">${esc(t.endpoint)}</span></td><td>${badge(...health(t))}</td><td>${esc(rows(t,'identity')[0]?.product_version??'—')}</td><td>${esc(role(t))}</td><td>${fmt(rows(t,'mysql_status')[0]?.Threads_connected)} / ${fmt(rows(t,'mysql_status')[0]?.Threads_running)}</td><td>${fmt(rows(t,'mysql_status')[0]?.Uptime)} 秒</td></tr>`).join('')));}
 function topology(){return card('MySQL 经典复制',table(['实例 / 通道','状态','接收线程 / 应用线程','延迟','错误号 I/O / SQL','已执行 GTID'],list().flatMap(t=>{
  const channels=rows(t,'mysql_replication');if(!channels.length)return [`<tr><td>${esc(t.name)}</td><td colspan="5">${esc(!t.connected||age(t)>180||age(t)<-30?'当前数据不可用':status(t)[0])}；${esc(role(t))}</td></tr>`];
  return channels.map(r=>`<tr><td>${esc(t.name)}<span class="subtext">${esc(r.Channel_Name||'默认通道')}</span></td><td>${badge(...(age(t)>180||age(t)<-30||!t.connected?['数据不可用','unknown']:status(t)))}</td><td>${esc(r.Replica_IO_Running??'未知')} / ${esc(r.Replica_SQL_Running??'未知')}</td><td>${r.Seconds_Behind_Source==null?'未知':fmt(r.Seconds_Behind_Source)+' 秒'}</td><td>${fmt(r.Last_IO_Errno)} / ${fmt(r.Last_SQL_Errno)}</td><td class="mono">${esc(r.Executed_Gtid_Set??'范围受限或未提供')}</td></tr>`);
 }).join(''))+'<div class="data-note">延迟为空不会当作零；线程状态与延迟分别判断。未配置副本通道不能证明实例是主库。角色按每次采样展示，不执行故障转移。</div>');}
 function render(){
  if(state.page==='topology')return topology();
  if(state.page==='alerts')return objects()+topology();
  const t=list().find(t=>t.id===state.target)??list()[0];
  if(state.page==='performance')return card(`${esc(t?.name??'MySQL')} · 性能`,historyControls()+'<div class="data-note">QPS = ΔQueries / 实际秒数。重启、来源切换、计数器重置和采样缺口会中断曲线。</div>')+`<div class="grid-equal">${['qps','connections','threadsRunning'].map(performanceCard).join('')}</div>`;
  if(state.page==='collectors')return objects()+card('MySQL 采集查询',table(['实例','查询','状态','错误号','采集时间'],list().flatMap(t=>(t.queries??[]).map(q=>`<tr><td>${esc(t.name)}</td><td>${esc(q.name)}</td><td>${esc(q.status)}</td><td>${fmt(q.errorNumber)}</td><td>${esc(date(q.observedAt))}</td></tr>`)).join('')));
  return (state.page==='overview'?engineCards():'')+objects()+topology()+(state.page==='inventory'?card('可见 schema',table(['名称','字符集','排序规则'],rows(t,'mysql_databases').map(r=>`<tr><td>${esc(r.name)}</td><td>${esc(r.character_set)}</td><td>${esc(r.collation_name)}</td></tr>`).join(''))):'');
 }
 return {render,topology,status};
})();
