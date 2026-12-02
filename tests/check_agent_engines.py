"""Authenticated localhost Receiver/Portal capability checks and UI fixtures.

Creates one unbound synthetic Agent and deletes it in finally. Never saves a
target, changes a real Agent declaration, or connects to a database.
"""
import copy
import json
import uuid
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
    browser = p.chromium.launch(executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.goto('https://localhost:8443/')
    secret = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secret['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data !== null')
    api = context.request
    csrf = api.get('https://localhost:8443/api/session').json()['csrfToken']
    headers = {'X-CSRF-Token': csrf}

    def management():
        return api.get('https://localhost:8443/api/management').json()

    def post(path, data):
        return api.post('https://localhost:8443' + path, data=data, headers=headers)

    agent = 'engine-probe-' + uuid.uuid4().hex[:8]
    registered = False
    try:
        current = management()['configuration']
        response = post('/api/management/collectors', {'collector': {'id': agent, 'name': 'Synthetic capability probe', 'enabled': False, 'intervalSeconds': 60}, 'revision': current['revision']})
        check('synthetic unbound Agent can register', response.ok)
        registered = True
        token = response.json()['token']
        auth = {'Authorization': 'Bearer ' + token}

        def capability():
            return next((c for c in management()['capabilities'] if c['collectorId'] == agent), None)

        def reject_target(name):
            current = management()['configuration']
            target = {'id': 'synthetic-mysql-probe', 'name': 'Synthetic MySQL probe', 'environment': 'Synthetic', 'host': 'db.example.invalid', 'port': 3306, 'database': 'information_schema', 'kind': 'instance', 'trustServerCertificate': False, 'enabled': True, 'collectors': [agent], 'preferredCollector': agent, 'databaseType': 'mysql', 'credentialRef': 'synthetic'}
            response = post('/api/management/targets', {'target': target, 'revision': current['revision']})
            check(name, response.status == 400 and 'MySQL' in response.text())
            check(name + ' leaves configuration unchanged', management()['configuration'] == current)

        check('registration alone does not invent engine support', capability() is None)
        reject_target('server rejects unreported MySQL binding')
        response = api.get('https://localhost:10081/api/v1/agent/config', headers=auth)
        check('old headerless Agent still obtains assignment', response.ok)
        check('Receiver persists headerless SQL Server capability', capability()['engines'] == ['sqlserver'])
        reject_target('server rejects legacy MySQL binding')
        before = capability()
        response = api.get('https://localhost:10081/api/v1/agent/config', headers={'Authorization': 'Bearer ' + '0' * 64, 'X-DBMonitor-Engines': 'sqlserver,mysql'})
        check('unauthenticated declaration cannot alter capability', response.status == 401 and capability() == before)
        response = api.get('https://localhost:10081/api/v1/agent/config', headers={**auth, 'X-DBMonitor-Engines': ' MYSQL, sqlserver,mysql,oracle '})
        check('Receiver persists normalized authenticated dual engines', response.ok and capability()['engines'] == ['sqlserver', 'mysql'])
        response = api.post('https://localhost:10081/api/v1/agent/heartbeat', headers=auth, data={'host': 'SYNTHETIC', 'version': '99.99.99', 'revision': 0, 'queued': 0})
        check('high version without engine header does not imply MySQL', response.ok and capability()['engines'] == ['sqlserver'])
        response = api.post('https://localhost:10081/api/v1/agent/heartbeat', headers={**auth, 'X-DBMonitor-Engines': 'sqlserver,mysql'}, data={'host': 'SYNTHETIC', 'version': 'test', 'revision': 0, 'queued': 0})
        check('heartbeat also updates engine declarations', response.ok and capability()['engines'] == ['sqlserver', 'mysql'])
        response = api.get('https://localhost:10081/api/v1/agent/config', headers=auth)
        check('latest rollback removes previous MySQL capability', response.ok and capability()['engines'] == ['sqlserver'])
        reject_target('server rechecks capability after rollback')

        # Fixture-only management response: no synthetic UI entities are saved.
        fixture = copy.deepcopy(management())
        fixture['configuration']['collectors'] += [
            {'id': 'fixture-unknown', 'name': 'Unknown fixture', 'enabled': True, 'intervalSeconds': 60},
            {'id': 'fixture-modern', 'name': 'Modern fixture', 'enabled': True, 'intervalSeconds': 60}]
        fixture['capabilities'].append({'collectorId': 'fixture-modern', 'observedAt': '2026-12-02T00:00:00Z', 'engines': ['sqlserver', 'mysql']})
        fixture['enrollment']['requests'].append({'collectorId': 'fixture-pending-old', 'host': 'Pending old fixture', 'version': '1.1.0', 'status': 'pending', 'sourceIp': '192.0.2.1'})
        fixture['capabilities'].append({'collectorId': 'fixture-pending-old', 'observedAt': '2026-12-02T00:00:00Z', 'engines': ['sqlserver']})
        page.route('**/api/management', lambda route: route.fulfill(json=fixture))
        page.locator('.nav [data-page="management"]').click()
        page.locator('[data-mg="new-target"]').wait_for()
        legacy_row = page.locator('tr').filter(has=page.locator('[data-edit-collector="' + agent + '"]'))
        check('Agent table exposes SQL Server and MySQL support separately', 'SQL Server：支持' in legacy_row.inner_text() and 'MySQL：不支持' in legacy_row.inner_text())
        page.screenshot(path=str(RUNTIME / 'agent-engines-list.png'), full_page=True)
        page.locator('[data-mg="new-target"]').click()
        check('legacy and unreported Agents remain selectable for SQL Server', page.locator('[name="collector:' + agent + '"]').is_enabled() and page.locator('[name="collector:fixture-unknown"]').is_enabled())
        page.locator('[name="databaseType"]').select_option('mysql')
        check('MySQL disables legacy and unreported Agent options', page.locator('[name="collector:' + agent + '"]').is_disabled() and page.locator('[name="collector:fixture-unknown"]').is_disabled())
        check('MySQL capable Agent option remains enabled', page.locator('[name="collector:fixture-modern"]').is_enabled())
        page.locator('[name="collector:fixture-modern"]').check()
        check('capable selection enables save', page.locator('#targetForm button[type="submit"]').is_enabled())
        page.screenshot(path=str(RUNTIME / 'agent-engines-choices.png'), full_page=True)
        page.locator('[name="databaseType"]').select_option('sqlserver')
        page.locator('[name="collector:' + agent + '"]').check()
        page.locator('[name="databaseType"]').select_option('mysql')
        check('switching engine flags retained incompatible selections', page.locator('#targetForm button[type="submit"]').is_disabled() and '未声明支持 MySQL' in page.locator('#assignmentPreview').inner_text())
        page.locator('[name="collector:' + agent + '"]').uncheck()
        check('removing incompatible backup permits save', page.locator('#targetForm button[type="submit"]').is_enabled())
        page.locator('[data-mg="cancel"]').click()
        page.locator('[data-enrollment-approve="fixture-pending-old"]').click()
        mysql_id = next(t['id'] for t in fixture['configuration']['targets'] if t.get('databaseType') == 'mysql')
        check('approval form blocks legacy MySQL target binding', page.locator('[name="target:' + mysql_id + '"]').is_disabled())
        check('approval identifies pending Agent capability', 'MySQL：不支持' in page.locator('#content').inner_text())
        page.locator('[data-mg="cancel"]').click()
        page.set_viewport_size({'width': 390, 'height': 844})
        page.screenshot(path=str(RUNTIME / 'agent-engines-mobile.png'), full_page=True)
        check('capability table has no mobile body overflow', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
        check('no browser JavaScript errors', not errors)
    finally:
        if registered:
            current = management()['configuration']
            response = post('/api/management/collectors/' + agent + '/delete', {'confirmation': agent, 'revision': current['revision']})
            check('synthetic Agent is deleted after verification', response.ok)
            check('deleted Agent capability is removed', capability() is None)
        browser.close()

print(f'{len(checks)} Agent capability browser/API checks passed')
