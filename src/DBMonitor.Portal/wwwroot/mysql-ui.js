'use strict';
const MySqlUI = (() => {
 const list = () => targets().filter(t => t.databaseType === 'mysql');
 const yes = value => value === true || value === 1 || value === '1' || value === 'ON';
 const fresh = t => !state.error && t.connected && age(t) <= 180 && age(t) >= -30;
 const available = t => fresh(t) && queryOk(t, 'mysql_replication');

 function role(t) {
  if (!queryOk(t, 'mysql_replication') || !queryOk(t, 'mysql_variables')) return '角色未知';
  const vars = rows(t, 'mysql_variables')[0];
  return rows(t, 'mysql_replication').length ? 'Replica' : yes(vars?.read_only) ? '只读实例（未配置副本通道）' : '可写实例（未配置副本通道）';
 }

 function threadStatus(t, row) {
  if (!available(t)) return ['线程状态未知', 'unknown'];
  if (row.Replica_IO_Running != null && row.Replica_IO_Running !== 'Yes' ||
      row.Replica_SQL_Running != null && row.Replica_SQL_Running !== 'Yes' ||
      Number(row.Last_IO_Errno) > 0 || Number(row.Last_SQL_Errno) > 0) return ['复制线程异常', 'bad'];
  if (row.Replica_IO_Running == null || row.Replica_SQL_Running == null) return ['线程状态未知', 'unknown'];
  return ['复制线程运行', 'ok'];
 }

 function lagObservation(t, row) {
  const delay = row.Seconds_Behind_Source;
  if (threadStatus(t, row)[1] !== 'ok' || delay == null || String(delay).trim() === '' ||
      !Number.isFinite(Number(delay)) || Number(delay) < 0) return null;
  return Number(delay);
 }

 function status(t) {
  if (!available(t)) return ['复制状态未知', 'unknown'];
  const channels = rows(t, 'mysql_replication');
  if (channels.some(row => threadStatus(t, row)[1] === 'bad')) return ['复制线程异常', 'bad'];
  if (channels.some(row => threadStatus(t, row)[1] === 'unknown')) return ['复制线程状态未知', 'unknown'];
  if (channels.some(row => lagObservation(t, row) == null)) return ['复制延迟未知', 'unknown'];
  return channels.length ? ['复制线程运行', 'ok'] : ['未配置副本通道', 'ok'];
 }

 function currentIssue(t) {
  if (!fresh(t)) return null;
  const [label, type] = status(t);
  if (type === 'ok') return null;
  if (type === 'bad') return {
   title: 'MySQL 复制线程异常', ruleId: 'mysql_replication', type,
   detail: '复制线程停止或返回错误；延迟观测单独判断，请查看集群与复制。'
  };
  return {
   title: 'MySQL 复制观测不完整', checkId: 'mysql_replication_observation', type: 'unknown',
   detail: `${label}；请检查复制查询、线程字段及延迟读数。当前观测不足，未据此判定复制故障。`
  };
 }

 function objects() {
  return card('MySQL 实例', table(['实例 / 地址', '状态', '版本', '角色', '连接数 / 活动线程', '运行时间'], list().map(t =>
   `<tr><td><button class="instance-link" data-target="${esc(t.id)}">${esc(t.name)}</button><span class="subtext">${esc(t.endpoint)}</span></td><td>${badge(...health(t))}</td><td>${esc(rows(t, 'identity')[0]?.product_version ?? '—')}</td><td>${esc(role(t))}</td><td>${fmt(rows(t, 'mysql_status')[0]?.Threads_connected)} / ${fmt(rows(t, 'mysql_status')[0]?.Threads_running)}</td><td>${fmt(rows(t, 'mysql_status')[0]?.Uptime)} 秒</td></tr>`).join('')));
 }

 function topology() {
  return card('MySQL 经典复制', table(['实例 / 通道', '线程状态', '接收线程 / 应用线程', '延迟观测', '错误号 I/O / SQL', '已执行 GTID'], list().flatMap(t => {
   const channels = rows(t, 'mysql_replication');
   if (!channels.length) return [`<tr><td>${esc(t.name)}</td><td colspan="5">${esc(status(t)[0])}；${esc(role(t))}</td></tr>`];
   return channels.map(row => {
    const delay = lagObservation(t, row);
    return `<tr><td>${esc(t.name)}<span class="subtext">${esc(row.Channel_Name || '默认通道')}</span></td><td>${badge(...threadStatus(t, row))}</td><td>${esc(row.Replica_IO_Running ?? '未知')} / ${esc(row.Replica_SQL_Running ?? '未知')}</td><td>${delay == null ? badge('延迟未知', 'unknown') : esc(fmt(delay)) + ' 秒'}</td><td>${fmt(row.Last_IO_Errno)} / ${fmt(row.Last_SQL_Errno)}</td><td class="mono">${esc(row.Executed_Gtid_Set ?? '范围受限或未提供')}</td></tr>`;
   });
  }).join('')) + '<div class="data-note">复制线程异常与复制延迟偏高使用两条独立告警规则，阈值和连续次数以「告警规则」为准。线程停止、错误或延迟为空时，延迟观测为未知。未配置副本通道不能证明实例是主库；此页不执行故障转移。</div>');
 }

 function render() {
  if (state.page === 'topology') return topology();
  if (state.page === 'alerts') return alerts() + objects() + topology();
  if (state.page === 'collectors') return collectors();
  const t = list().find(t => t.id === state.target) ?? list()[0];
  if (state.page === 'performance') return card(`${esc(t?.name ?? 'MySQL')} · 性能`, historyControls() + '<div class="data-note">QPS = ΔQueries / 实际秒数。重启、来源切换、计数器重置和采样缺口会中断曲线。</div>') + `<div class="grid-equal">${['qps', 'connections', 'threadsRunning'].map(performanceCard).join('')}</div>`;
  return (state.page === 'overview' ? engineCards() + AttentionUI.render() : '') + objects() + topology() + (state.page === 'inventory' ? card('可见 schema', table(['名称', '字符集', '排序规则'], rows(t, 'mysql_databases').map(row => `<tr><td>${esc(row.name)}</td><td>${esc(row.character_set)}</td><td>${esc(row.collation_name)}</td></tr>`).join(''))) : '');
 }
 return {render, topology, status, currentIssue, threadStatus, lagObservation};
})();
