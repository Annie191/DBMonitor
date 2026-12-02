"""Browser-only activity/permission regressions; backend responses are fixtures.

No database or monitoring configuration changes. Requires the localhost demo.
The check and summary scripts are loaded from the workspace without deployment.
Real database fault verification lives in check_mysql_replication_live.py.
"""
import copy
import json
from datetime import datetime, timezone
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / '.local/mysql-demo'
checks = []


def check(name, valid):
    if not valid:
        raise AssertionError(name)
    checks.append(name)
    print('PASS ' + name, flush=True)


with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    for name in ['portal.js', 'mysql-ui.js', 'attention-ui.js']:
        source = (ROOT / 'src/DBMonitor.Portal/wwwroot' / name).read_text(encoding='utf-8')
        page.route('**/' + name, lambda route, request, content=source: route.fulfill(body=content, content_type='application/javascript'))
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.goto('https://localhost:8443/')
    secret = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secret['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data?.batch?.targets?.some(t=>t.id === "mysql-replica")')
    fixture = copy.deepcopy(context.request.get('https://localhost:8443/api/alerts/overview').json())
    thread = {'id': '11111111-1111-1111-1111-111111111111', 'target_id': 'mysql-replica', 'title': 'MySQL 复制线程异常', 'rule_id': 'mysql_replication', 'severity': 'critical', 'triggered_at': '2026-12-02T00:00:00Z'}
    lag = {'id': '22222222-2222-2222-2222-222222222222', 'target_id': 'mysql-replica', 'title': 'MySQL 复制延迟偏高', 'rule_id': 'mysql_replication_lag', 'severity': 'warning', 'triggered_at': '2026-12-02T00:00:00Z'}
    fixture['activeChecks'] = [thread, lag]
    fixture['attention'] = [{**thread, 'active_count': 2, 'active_since': '2026-12-02T00:00:00Z'}]
    fail_overview = False

    def overview_response(route):
        if fail_overview:
            route.fulfill(status=503, json={'error': 'fixture overview unavailable'})
        else:
            route.fulfill(json=fixture)

    page.route('**/api/alerts/overview', overview_response)
    for engine in ['all', 'mysql']:
        page.locator('#engineFilter').select_option(engine)
        page.locator('#refresh').click()
        page.wait_for_function('() => issues().some(p=>p.incidentId === "22222222-2222-2222-2222-222222222222")')
        text = page.locator('[data-attention-row="mysql-replica"]').inner_text()
        check(engine + ' homepage preserves both server replication incidents', 'MySQL 复制线程异常' in text and 'MySQL 复制延迟偏高' in text)
    page.locator('[data-attention-alert="mysql-replica"]').click()
    check('MySQL alert navigation preserves engine instead of forcing SQL Server', page.locator('#engineFilter').input_value() == 'mysql')
    page.locator('#sectionTabs [data-page="alerts"]').click()
    page.wait_for_function('() => state.page === "alerts"')
    page.locator('#refresh').click()
    page.locator('[data-check-rule="mysql_replication_lag"]').wait_for()
    check('current checks show both server incidents', page.locator('[data-check-rule="mysql_replication_lag"]').count() == 1 and page.locator('[data-check-rule="mysql_replication"]').count() == 1)
    check('current check rows retain server incident identifiers', page.locator('[data-check-rule="mysql_replication_lag"]').get_attribute('data-check-incident') == lag['id'])
    # Server activity persists through a healthy current sample, awaiting recovery.
    proof = page.evaluate('''() => {
        const target=state.data.batch.targets.find(t=>t.id==='mysql-replica');
        const saved=structuredClone(target);
        try {
            target.connected=true; target.observedAt=new Date().toISOString();
            const query=target.queries.find(q=>q.name==='mysql_replication');
            query.status='ok'; query.observedAt=target.observedAt;
            query.rows=[{Replica_IO_Running:'Yes',Replica_SQL_Running:'Yes',Seconds_Behind_Source:0,Last_IO_Errno:0,Last_SQL_Errno:0}];
            return {status:MySqlUI.status(target)[1], active:issues().filter(p=>p.incidentId).map(p=>p.ruleId)};
        } finally {Object.assign(target,saved);}
    }''')
    check('healthy current lag does not hide still-active server incident', proof['status'] == 'ok' and 'mysql_replication_lag' in proof['active'])
    denied = page.evaluate('''() => {
        const saved=state.targetPermissions['mysql-replica'];
        try {
            state.targetPermissions['mysql-replica']=saved.filter(p=>p!=='alerts.read');
            return issues().filter(p=>p.targetId==='mysql-replica'&&p.incidentId).length;
        } finally {state.targetPermissions['mysql-replica']=saved;}
    }''')
    check('target permission revocation hides cached server incidents', denied == 0)
    fixture['activeChecks'] = [lag]
    fixture['attention'] = [{**lag, 'active_count': 1, 'active_since': '2026-12-02T00:00:00Z'}]
    page.locator('#refresh').click()
    page.wait_for_function('() => !issues().some(p=>p.incidentId === "11111111-1111-1111-1111-111111111111")')
    check('resolved thread does not hide independent active lag', page.locator('[data-check-rule="mysql_replication_lag"]').count() == 1)
    fixture['activeChecks'] = []
    fixture['attention'] = []
    page.locator('#refresh').click()
    page.wait_for_function('() => !issues().some(p=>p.incidentId)')
    check('server recovery removes activity from current checks', page.locator('[data-check-incident]:not([data-check-incident=""])').count() == 0)
    del fixture['activeChecks']
    page.locator('#refresh').click()
    page.wait_for_function('() => AttentionUI.checkNotice().includes("暂未提供完整活动告警清单")')
    check('older server without activity list has explicit coverage notice', '暂未提供完整活动告警清单' in page.locator('#content').inner_text())
    page.locator('.nav [data-page="overview"]').click()
    check('homepage detects attention without complete activeChecks', '暂未提供完整活动告警清单' in page.locator('.attention-note').inner_text())
    check('homepage and current checks share the coverage notice', page.locator('.attention-note').inner_text() == page.evaluate('() => AttentionUI.checkNotice()'))
    check('incomplete legacy coverage never confirms no unresolved alerts', '当前可见对象没有未恢复告警' not in page.locator('.attention-empty').inner_text())
    check('legacy homepage coverage has warning styling', page.locator('.attention-note.attention-warning').count() == 1)
    fixture['attention'] = [{**thread, 'active_count': 1, 'active_since': '2026-12-02T00:00:00Z'}]
    page.locator('#refresh').click()
    page.locator('[data-attention-row="mysql-replica"]').wait_for()
    check('legacy representative record remains visible with incomplete coverage notice', 'MySQL 复制线程异常' in page.locator('[data-attention-row="mysql-replica"]').inner_text() and '暂未提供完整活动告警清单' in page.locator('.attention-note').inner_text())
    fixture['activeChecks'] = []
    fixture['attention'] = {}
    page.locator('#refresh').click()
    page.wait_for_function('() => AttentionUI.checkNotice().includes("暂未提供告警摘要")')
    check('invalid summary array is reported without a false empty confirmation', '暂未提供告警摘要' in page.locator('.attention-note').inner_text() and '当前可见对象没有未恢复告警' not in page.locator('.attention-empty').inner_text())
    fixture['attention'] = []
    fixture['engineTick'] = '2000-01-01T00:00:00Z'
    page.locator('#refresh').click()
    page.wait_for_function('() => AttentionUI.checkNotice().includes("更新状态需检查")')
    check('stale coverage has shared warning and no false empty confirmation', page.locator('.attention-note').inner_text() == page.evaluate('() => AttentionUI.checkNotice()') and page.locator('.attention-note.attention-warning').count() == 1 and '当前可见对象没有未恢复告警' not in page.locator('.attention-empty').inner_text())
    fixture['engineTick'] = datetime.now(timezone.utc).isoformat()
    page.locator('#refresh').click()
    page.wait_for_function('() => AttentionUI.checkNotice().startsWith("合并当前采样")')
    check('complete fresh empty coverage still confirms no unresolved alerts', page.locator('.attention-note.attention-warning').count() == 0 and '当前可见对象没有未恢复告警' in page.locator('.attention-empty').inner_text())
    fail_overview = True
    page.locator('#refresh').click()
    page.wait_for_function('() => AttentionUI.checkNotice().includes("告警读取失败")')
    check('failed read uses shared warning and cannot confirm recovery', page.locator('.attention-note').inner_text() == page.evaluate('() => AttentionUI.checkNotice()') and page.locator('.attention-note.attention-warning').count() == 1 and '当前可见对象没有未恢复告警' not in page.locator('.attention-empty').inner_text())
    check('no browser JavaScript errors', not errors)
    browser.close()

print(f'{len(checks)} active-check browser fixture checks passed')
