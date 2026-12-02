"""Portal regression against the isolated localhost demo; no DB/configuration writes.

Requires Start-MySqlDemo.ps1, Playwright and Edge. Replication edge cases use
in-memory snapshots; they do not stop real replication or create incidents.
The check and summary scripts are loaded from the workspace without deployment.
"""
import json
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / '.local/mysql-demo'
checks = []


def check(name, condition):
    if not condition:
        raise AssertionError(name)
    checks.append(name)
    print('PASS ' + name, flush=True)


with sync_playwright() as p:
    browser = p.chromium.launch(
        executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
        headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    for name in ['portal.js', 'mysql-ui.js', 'attention-ui.js', 'management.js']:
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
    page.wait_for_function('() => state.data?.batch?.targets?.some(t => t.databaseType === "mysql")')
    page.locator('.nav [data-page="management"]').click()
    page.locator('[data-mg="new-target"]').wait_for()
    check('management explains both database engines', 'SQL Server / MySQL' in page.locator('#content').inner_text())
    page.locator('[data-mg="new-target"]').click()
    page.locator('[name="name"]').fill('Synthetic draft')
    page.locator('[name="id"]').fill('synthetic-draft')
    page.locator('[name="host"]').fill('db.example.invalid')
    page.locator('[name="databaseType"]').select_option('mysql')
    check('MySQL authentication describes local credentials and TLS', '本机凭据' in page.locator('#target-auth-help').inner_text() and 'TLS VerifyFull' in page.locator('#target-auth-help').inner_text())
    check('MySQL agent guidance does not require domain database authentication', '域服务账户' not in page.locator('#target-agent-help').inner_text())
    check('MySQL instance guidance covers five query groups', '五组查询' in page.locator('#target-kind-help').inner_text() and 'Always On' not in page.locator('#target-kind-help').inner_text())
    check('MySQL connection guidance matches information_schema', 'information_schema' in page.locator('#target-connection-help').text_content() and 'master' not in page.locator('#target-connection-help').text_content())
    check('MySQL defaults and strict TLS controls', page.locator('[name="port"]').input_value() == '3306' and page.locator('[name="database"]').input_value() == 'information_schema' and page.locator('[name="trustServerCertificate"]').count() == 0)
    check('engine switch preserves draft fields', page.locator('[name="name"]').input_value() == 'Synthetic draft' and page.locator('[name="id"]').input_value() == 'synthetic-draft' and page.locator('[name="host"]').input_value() == 'db.example.invalid')
    check('MySQL asks for reference without database password', page.locator('[name="credentialRef"]').count() == 1 and page.locator('#targetForm input[type="password"]').count() == 0)
    page.screenshot(path=str(RUNTIME / 'polish-mysql-form-desktop.png'), full_page=True)
    page.locator('[name="databaseType"]').select_option('sqlserver')
    check('SQL Server restores integrated authentication and defaults', 'Windows 集成身份验证' in page.locator('#target-auth-help').inner_text() and page.locator('[name="port"]').input_value() == '1433' and page.locator('[name="database"]').input_value() == 'master')
    check('SQL Server restores SQL certificate option', page.locator('[name="credentialRef"]').count() == 0 and page.locator('[name="trustServerCertificate"]').count() == 1)
    page.locator('[name="kind"]').select_option('listener')
    check('SQL Server Listener guidance follows kind selection', '实际连接到的节点' in page.locator('#target-kind-help').inner_text())
    page.locator('[data-mg="cancel"]').click()
    page.locator('#sectionTabs [data-page="collectors"]').click()
    for engine in ['all', 'mysql']:
        page.locator('#engineFilter').select_option(engine)
        text = page.locator('#content').inner_text()
        check(engine + ' collector view advertises dual engines and connected MySQL demo', 'SQL Server / MySQL' in text and '已接入 Demo' in text and '待配置' not in text)
        names = page.locator('[data-query-target="mysql-primary"]').evaluate_all('(elements) => elements.map(e => e.dataset.query)')
        check(engine + ' collector view lists all five MySQL query groups', names == ['identity', 'mysql_status', 'mysql_variables', 'mysql_replication', 'mysql_databases'])
        check(engine + ' query rows display actual successful status', all('ok' in row.inner_text() for row in page.locator('[data-query-target="mysql-primary"]').all()))
    page.screenshot(path=str(RUNTIME / 'polish-collectors-desktop.png'), full_page=True)
    page.locator('.nav [data-page="topology"]').click()
    check('replication table separates thread and lag observations', '线程状态' in page.locator('#content').inner_text() and '延迟观测' in page.locator('#content').inner_text())
    # Exercise current production JS with synthetic rows, retaining the real state.
    result = page.evaluate('''() => {
        const target = structuredClone(targets().find(t => t.databaseType === 'mysql'));
        target.connected = true;
        target.observedAt = new Date().toISOString();
        const query = target.queries.find(q => q.name === 'mysql_replication');
        query.status = 'ok'; query.observedAt = target.observedAt;
        const row = {Replica_IO_Running:'Yes', Replica_SQL_Running:'No',
                     Last_IO_Errno:0, Last_SQL_Errno:0, Seconds_Behind_Source:null};
        query.rows = [row];
        const stopped = [MySqlUI.threadStatus(target,row)[1],MySqlUI.lagObservation(target,row)];
        row.Seconds_Behind_Source=61;
        const stoppedNumeric = MySqlUI.lagObservation(target,row);
        row.Replica_SQL_Running='Yes';
        const healthyLag = [MySqlUI.threadStatus(target,row)[1],MySqlUI.lagObservation(target,row)];
        row.Seconds_Behind_Source=null;
        const nullLag = [MySqlUI.threadStatus(target,row)[1],MySqlUI.lagObservation(target,row)];
        const invalid = ['', -1, 'NaN', 'Infinity'].map(value => {
            row.Seconds_Behind_Source=value; return MySqlUI.lagObservation(target,row);
        });
        row.Seconds_Behind_Source=0; row.Last_SQL_Errno=1062;
        const errorLag = [MySqlUI.threadStatus(target,row)[1],MySqlUI.lagObservation(target,row)];
        row.Last_SQL_Errno=0;
        target.observedAt=new Date(Date.now()-181000).toISOString();
        return {stopped,stoppedNumeric,healthyLag,nullLag,invalid,errorLag,
                stale:MySqlUI.lagObservation(target,row)};
    }''')
    check('stopped SQL thread is bad while NULL lag remains unknown', result['stopped'] == ['bad', None])
    check('stopped thread cannot reuse retained numeric lag', result['stoppedNumeric'] is None)
    check('healthy threads preserve valid 61 second observation', result['healthyLag'] == ['ok', 61])
    check('healthy threads with NULL lag show unknown lag independently', result['nullLag'] == ['ok', None])
    check('invalid lag values remain unknown', result['invalid'] == [None] * 4)
    check('replication error invalidates numeric lag', result['errorLag'] == ['bad', None])
    check('stale observations do not display valid lag', result['stale'] is None)
    query_states = page.evaluate('''() => {
        const saved = state.data;
        try {
            const target = structuredClone(targets().find(t => t.databaseType === 'mysql'));
            target.observedAt=new Date().toISOString();
            target.queries=target.queries.filter(q=>q.name!=='mysql_databases');
            const query=target.queries.find(q=>q.name==='mysql_status');
            query.status='permission_denied'; query.errorNumber=1227;
            state.data={expectedTargets:[target],batch:{targets:[target]}};
            const element=document.createElement('div'); element.innerHTML=collectors();
            const failed=element.querySelector('[data-query="mysql_status"]');
            const missing=element.querySelector('[data-query="mysql_databases"]');
            const result={failed:failed.textContent,failedClass:failed.querySelector('.status').className,
                missing:missing.textContent,missingClass:missing.querySelector('.status').className,
                count:element.querySelectorAll('[data-query]').length};
            state.data={expectedTargets:[],batch:{targets:[]}};
            element.innerHTML=collectors(); result.empty=element.textContent;
            return result;
        } finally {state.data=saved;}
    }''')
    check('failed query keeps actual error and warning state', 'permission_denied' in query_states['failed'] and '1227' in query_states['failed'] and 'warn' in query_states['failedClass'])
    check('missing MySQL query still appears as unknown among five groups', query_states['count'] == 5 and '尚未采集' in query_states['missing'] and 'unknown' in query_states['missingClass'])
    check('empty collector scope does not claim fresh samples', '等待新鲜采样' in query_states['empty'] and '最近采样可用' not in query_states['empty'])
    page.set_viewport_size({'width': 390, 'height': 844})
    page.screenshot(path=str(RUNTIME / 'polish-replication-mobile.png'), full_page=True)
    check('mobile replication view has no body overflow', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
    page.locator('.nav [data-page="management"]').click()
    page.locator('#sectionTabs [data-page="collectors"]').click()
    page.screenshot(path=str(RUNTIME / 'polish-collectors-mobile.png'), full_page=True)
    check('mobile collector view has no body overflow', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
    page.locator('.nav [data-page="alertHistory"]').click()
    page.locator('#sectionTabs [data-alert-section="rules"]').click()
    page.wait_for_function('() => AlertUI.rules?.some(r => r.id === "mysql_replication_lag")')
    text = page.locator('#content').inner_text()
    check('rule UI names thread and lag alerts independently', 'MySQL 复制线程异常' in text and 'MySQL 复制延迟偏高' in text)
    check('lag rule exposes editable seconds threshold', page.locator('[data-rule="mysql_replication_lag"] [name="threshold"]').is_enabled() and '有效复制延迟秒数' in page.locator('[data-rule="mysql_replication_lag"]').inner_text())
    check('thread rule remains a separate fixed state rule', page.locator('[data-rule="mysql_replication"] [name="threshold"]').is_disabled() and '与延迟规则独立' in page.locator('[data-rule="mysql_replication"]').inner_text())
    check('no browser JavaScript errors', not errors)
    browser.close()

print(f'{len(checks)} Portal checks passed')
