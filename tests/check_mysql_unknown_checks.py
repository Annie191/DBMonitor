"""UNKNOWN presentation regression with browser-only snapshots and source JS.

Requires the localhost demo, Playwright and Edge. No DB faults or API writes.
Workspace scripts are served only to this browser, without deploying the Demo.
"""
import copy
import json
from datetime import datetime, timedelta, timezone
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
    errors, mutations, scripts = [], [], []
    page.on('pageerror', lambda error: errors.append(str(error)))
    stylesheet = (ROOT / 'src/DBMonitor.Portal/wwwroot/portal.css').read_text(encoding='utf-8')
    page.route('**/portal.css', lambda route: route.fulfill(body=stylesheet, content_type='text/css'))
    for name in ['portal.js', 'mysql-ui.js', 'attention-ui.js']:
        source = (ROOT / 'src/DBMonitor.Portal/wwwroot' / name).read_text(encoding='utf-8')

        def serve(route, request, content=source, filename=name):
            scripts.append(filename)
            route.fulfill(body=content, content_type='application/javascript')

        page.route('**/' + name, serve)
    page.goto('https://localhost:8443/')
    secret = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secret['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data?.batch?.targets?.some(t=>t.id === "mysql-replica")')
    base = context.request.get('https://localhost:8443/api/snapshot').json()
    fixture = copy.deepcopy(base)
    meta = context.request.get('https://localhost:8443/api/alerts/overview').json()
    meta['activeChecks'] = []
    meta['attention'] = []
    page.route('**/api/snapshot', lambda route: route.fulfill(json=fixture))
    page.route('**/api/alerts/overview', lambda route: route.fulfill(json=meta))
    page.on('request', lambda request: mutations.append(request.url) if request.method != 'GET' else None)

    def row(io='Yes', sql='Yes', lag=0):
        return {'Channel_Name': 'fixture', 'Replica_IO_Running': io, 'Replica_SQL_Running': sql,
                'Seconds_Behind_Source': lag, 'Last_IO_Errno': 0, 'Last_SQL_Errno': 0}

    def apply(name, channels, query_status='ok', omit=False, age=0):
        global fixture
        fixture = copy.deepcopy(base)
        fixture['_fixtureCase'] = name
        target = next(t for t in fixture['batch']['targets'] if t['id'] == 'mysql-replica')
        target['connected'] = True
        target['observedAt'] = (datetime.now(timezone.utc) - timedelta(seconds=age)).isoformat()
        query = next(q for q in target['queries'] if q['name'] == 'mysql_replication')
        query.update(status=query_status, observedAt=target['observedAt'], rows=channels)
        if omit:
            target['queries'] = [q for q in target['queries'] if q['name'] != 'mysql_replication']
        fixture['batch']['targets'] = [target]
        fixture['expectedTargets'] = [t for t in fixture['expectedTargets'] if t['id'] == target['id']]
        page.locator('#refresh').click()
        page.wait_for_function('name => state.data?._fixtureCase === name && !state.busy', arg=name)

    page.locator('.nav [data-page="alertHistory"]').click()
    page.locator('#sectionTabs [data-page="alerts"]').click()
    for engine in ['all', 'mysql']:
        page.locator('#engineFilter').select_option(engine)
        apply('null-' + engine, [row(lag=None)])
        text = page.locator('#content').inner_text()
        check(engine + ' NULL delay appears as incomplete observation', 'MySQL 复制观测不完整' in text and '当前检查未发现异常' not in text)
        problem = page.locator('[data-check-kind="mysql_replication_observation"]')
        check(engine + ' NULL delay has UNKNOWN styling without incident identity', problem.locator('.status.unknown').count() == 1 and problem.get_attribute('data-check-incident') == '')
        neutral = problem.locator('.dot.unknown').evaluate('''element => {
            const probe=document.createElement('span');
            probe.style.backgroundColor='var(--muted)';document.body.append(probe);
            const neutral=getComputedStyle(element).backgroundColor===getComputedStyle(probe).backgroundColor;
            probe.remove();return neutral;
        }''')
        check(engine + ' UNKNOWN marker uses neutral styling', neutral)
        page.locator('.nav [data-page="overview"]').click()
        summary = page.locator('[data-attention-row="mysql-replica"]')
        check(engine + ' homepage lists UNKNOWN observation without an alert button', 'MySQL 复制观测不完整' in summary.inner_text() and summary.locator('.status.unknown').count() == 1 and summary.locator('[data-attention-alert]').count() == 0)
        page.locator('.nav [data-page="alertHistory"]').click()
        page.locator('#sectionTabs [data-page="alerts"]').click()
    page.screenshot(path=str(RUNTIME / 'mysql-unknown-current-desktop.png'), full_page=True)
    apply('unknown-thread', [row(io=None)])
    check('missing thread field stays UNKNOWN', page.locator('[data-check-kind="mysql_replication_observation"] .status.unknown').count() == 1)
    apply('missing-query', [], omit=True)
    check('missing replication query is not silently healthy', page.locator('[data-check-kind="mysql_replication_observation"] .status.unknown').count() == 1 and '当前检查未发现异常' not in page.locator('#content').inner_text())
    apply('failed-query', [], query_status='permission_denied')
    check('failed query preserves UNKNOWN observation and query failure explanation', page.locator('[data-check-kind="mysql_replication_observation"] .status.unknown').count() == 1 and 'permission_denied' in page.locator('#content').inner_text())
    apply('bad-thread', [row(sql='No', lag=61)])
    check('stopped SQL thread remains BAD instead of UNKNOWN', page.locator('[data-check-rule="mysql_replication"] .status.bad').count() == 1 and page.locator('[data-check-kind="mysql_replication_observation"]').count() == 0)
    apply('mixed-bad', [row(sql='No'), row(lag=None)])
    check('known bad channel takes precedence over unknown channel', page.locator('[data-check-rule="mysql_replication"] .status.bad').count() == 1 and page.locator('[data-check-kind="mysql_replication_observation"]').count() == 0)
    apply('healthy', [row()])
    check('healthy observation is absent from problem list', page.evaluate('() => issues().length === 0') and '当前检查未发现异常' in page.locator('#content').inner_text())
    apply('standalone', [])
    check('standalone empty channel list is not UNKNOWN', page.evaluate('() => issues().length === 0'))
    apply('stale', [row(lag=None)], age=181)
    check('stale target retains generic stale classification', '数据过期' in page.locator('#content').inner_text() and page.locator('[data-check-kind="mysql_replication_observation"]').count() == 0)
    meta['activeChecks'] = [{'id': '33333333-3333-3333-3333-333333333333', 'target_id': 'mysql-replica', 'title': 'MySQL 复制延迟偏高', 'rule_id': 'mysql_replication_lag', 'severity': 'warning', 'triggered_at': '2026-12-03T00:00:00Z'}]
    apply('unknown-with-active', [row(lag=None)])
    check('UNKNOWN observation and existing active lag incident stay distinct', page.locator('[data-check-kind="mysql_replication_observation"] .status.unknown').count() == 1 and page.locator('[data-check-rule="mysql_replication_lag"] .status.warn').count() == 1)
    page.set_viewport_size({'width': 390, 'height': 844})
    page.screenshot(path=str(RUNTIME / 'mysql-unknown-current-mobile.png'), full_page=True)
    check('mobile UNKNOWN checks do not overflow page width', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
    check('current workspace check and summary scripts were tested', set(scripts) == {'portal.js', 'mysql-ui.js', 'attention-ui.js'})
    check('observation UI performs no write requests or alert creation', not mutations)
    check('no browser JavaScript errors', not errors)
    browser.close()

print(f'{len(checks)} MySQL UNKNOWN browser checks passed')
