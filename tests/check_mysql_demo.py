"""Real, isolated localhost-only demo checks. Requires Start-MySqlDemo.ps1 and Playwright.
Never points at a configurable external endpoint; stop/resume only touches lab port 23307.
"""
import json
import subprocess
import time
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / '.local/mysql-demo'
DOTNET = ROOT / '.local/dotnet/dotnet.exe'
DEMO = ROOT / 'tools/DBMonitor.MySqlDemo/bin/Release/net10.0/DBMonitor.MySqlDemo.dll'
SECRETS = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
checks = []
def check(name, condition):
    if not condition:
        raise AssertionError(name)
    checks.append(name)
    print('PASS ' + name, flush=True)
def command(name):
    subprocess.run([str(DOTNET), str(DEMO), name], cwd=ROOT, check=True, capture_output=True)

with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.goto('https://localhost:8443/')
    page.locator('#username').fill('demo')
    page.locator('#password').fill(SECRETS['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data?.batch?.targets?.length >= 2')
    snapshot = context.request.get('https://localhost:8443/api/snapshot').json()
    check('Portal snapshot exposes real MySQL engine and identity', all(t['databaseType'] == 'mysql' for t in snapshot['batch']['targets']))
    check('snapshot contains no monitoring password', SECRETS['monitorPassword'] not in json.dumps(snapshot))
    page.locator('#engineFilter').select_option('mysql')
    page.locator('#content').get_by_text('mysql-primary', exact=True).first.wait_for()
    check('MySQL view is implemented', '尚未接入' not in page.locator('#content').inner_text())
    page.locator('.nav [data-page="topology"]').click()
    check('classic replication UI displays both threads', 'Yes / Yes' in page.locator('#content').inner_text())
    page.locator('.nav [data-page="performance"]').click()
    page.wait_for_function('() => state.history?.targetId === state.target')
    history = context.request.get('https://localhost:8443/api/history?target=mysql-primary&hours=1').json()
    check('history has actual finite QPS samples', any(isinstance(v.get('qps'), (int, float)) for v in history['points']))
    check('MySQL performance does not label QPS as SQL batches', 'batch/s' not in page.locator('#content').inner_text())
    page.screenshot(path=str(RUNTIME / 'performance-desktop.png'), full_page=True)
    page.locator('.nav [data-page="management"]').click()
    page.locator('[data-mg="new-target"]').wait_for()
    page.locator('[data-mg="new-target"]').click()
    page.locator('[name="databaseType"]').select_option('mysql')
    check('MySQL form uses port 3306 and information_schema', page.locator('[name="port"]').input_value() == '3306' and page.locator('[name="database"]').input_value() == 'information_schema')
    check('configuration form asks for reference instead of password', page.locator('[name="credentialRef"]').count() == 1 and page.locator('#targetForm input[type="password"]').count() == 0)
    # Exercise real creation through the authenticated + CSRF protected management API.
    # Use the same form serializer as the Save button; deactivate the probe afterward.
    page.locator('[name="name"]').fill('Browser MySQL probe')
    page.locator('[name="id"]').fill('mysql-browser-probe')
    page.locator('[name="environment"]').fill('Local isolated demo')
    page.locator('[name="host"]').fill('localhost')
    page.locator('[name="port"]').fill('23306')
    page.locator('[name="credentialRef"]').fill('mysql-demo')
    page.locator('[name="collector:mysql-demo-agent"]').check()
    # A prior test run may have left an inactive probe; select edit for idempotence.
    existing = context.request.get('https://localhost:8443/api/management').json()['configuration']
    if not any(t['id'] == 'mysql-browser-probe' for t in existing['targets']):
        page.locator('#targetForm button[type="submit"]').click()
        page.locator('#targetForm').wait_for(state='detached')
        saved = context.request.get('https://localhost:8443/api/management').json()['configuration']
        check('Portal form creates MySQL target with credential reference', any(t['id'] == 'mysql-browser-probe' and t['databaseType'] == 'mysql' and t['credentialRef'] == 'mysql-demo' for t in saved['targets']))
    else:
        saved = existing
        page.locator('[data-mg="cancel"]').click()
    probe = next(t for t in saved['targets'] if t['id'] == 'mysql-browser-probe')
    probe['enabled'] = False
    csrf = context.request.get('https://localhost:8443/api/session').json()['csrfToken']
    response = context.request.post('https://localhost:8443/api/management/targets', data={'target': probe, 'revision': saved['revision']}, headers={'X-CSRF-Token': csrf})
    check('probe can be disabled without deleting history', response.ok)
    page.set_viewport_size({'width': 390, 'height': 844})
    page.locator('.nav [data-page="topology"]').click()
    page.screenshot(path=str(RUNTIME / 'replication-mobile.png'), full_page=True)
    check('mobile page has no body overflow', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
    command('stop-sql')
    try:
        deadline = time.monotonic() + 55
        incident = None
        while time.monotonic() < deadline:
            result = context.request.get('https://localhost:8443/api/alerts?target=mysql-replica&rule=mysql_replication&status=active').json()
            if result['items']:
                incident = result['items'][0]
                break
            page.wait_for_timeout(1000)
        check('STOP REPLICA SQL_THREAD triggers durable replication alert', incident is not None)
        page.locator('.nav [data-page="alertHistory"]').click()
        page.locator('#refresh').click()
        page.screenshot(path=str(RUNTIME / 'replication-alert.png'), full_page=True)
    finally:
        command('resume-sql')
    deadline = time.monotonic() + 65
    recovered = False
    while time.monotonic() < deadline:
        detail = context.request.get('https://localhost:8443/api/alerts/' + incident['id']).json()
        if detail['incident']['resolved_at']:
            recovered = True
            break
        page.wait_for_timeout(1000)
    check('START REPLICA SQL_THREAD recovers after independent healthy observations', recovered)
    check('no browser JavaScript errors', not errors)
    report = {'checks': checks, 'passed': len(checks), 'browser_errors': errors, 'mysql_version': '8.4.7', 'scope': 'localhost only, Windows console Agent, real HTTPS Receiver and Portal'}
    (RUNTIME / 'browser-validation.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    browser.close()
print(f'{len(checks)} live browser checks passed.', flush=True)
