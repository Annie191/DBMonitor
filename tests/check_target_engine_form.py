"""Existing target engine locking and version labels, with browser fixtures.

Uses source JS and intercepts all target saves. No real configuration writes.
"""
import copy
import json
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / '.local/mysql-demo'
checks, saved = [], []


def check(name, valid):
    if not valid:
        raise AssertionError(name)
    checks.append(name)
    print('PASS ' + name, flush=True)


with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    for name in ['portal.js', 'mysql-ui.js', 'attention-ui.js', 'management.js']:
        source = (ROOT / 'src/DBMonitor.Portal/wwwroot' / name).read_text(encoding='utf-8')
        page.route('**/' + name, lambda route, request, content=source: route.fulfill(body=content, content_type='application/javascript'))
    page.goto('https://localhost:8443/')
    secret = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secret['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    fixture = copy.deepcopy(context.request.get('https://localhost:8443/api/management').json())
    collector = {'id': 'fixture-engine-agent', 'name': 'Engine fixture Agent', 'enabled': True, 'intervalSeconds': 60}
    common = {'name': 'Engine fixture', 'environment': 'Synthetic', 'host': 'db.example.invalid',
              'enabled': True, 'collectors': [collector['id']], 'preferredCollector': collector['id']}
    sql = {**common, 'id': 'fixture-existing-sql', 'databaseType': 'sqlserver', 'kind': 'listener',
           'port': 1444, 'database': 'custom_master', 'credentialRef': None, 'trustServerCertificate': True}
    mysql = {**common, 'id': 'fixture-existing-mysql', 'databaseType': 'mysql', 'kind': 'instance',
             'port': 3307, 'database': 'app_meta', 'credentialRef': 'fixture-credential', 'trustServerCertificate': False}
    fixture['configuration']['collectors'] = [collector]
    fixture['configuration']['targets'] = [sql, mysql]
    fixture['capabilities'] = [{'collectorId': collector['id'], 'engines': ['sqlserver', 'mysql'], 'observedAt': '2026-12-03T00:00:00Z'}]
    page.route('**/api/management', lambda route: route.fulfill(json=fixture))

    def save_response(route):
        saved.append(route.request.post_data_json['target'])
        route.fulfill(json={'configuration': fixture['configuration']})

    page.route('**/api/management/targets', save_response)
    page.locator('.nav [data-page="management"]').click()
    page.locator('[data-edit-target="fixture-existing-sql"]').wait_for()
    page.locator('[data-edit-target="fixture-existing-sql"]').click()
    check('existing SQL Server engine chooser is disabled', page.locator('[name="databaseType"]').is_disabled())
    check('existing target explains need for a new monitoring ID', '新监控标识' in page.locator('#target-database-type-help').inner_text())
    page.locator('[name="databaseType"]').evaluate("element => {element.value='mysql';element.dispatchEvent(new Event('change',{bubbles:true}));}")
    check('forced existing engine change restores original connection fields', page.locator('[name="databaseType"]').input_value() == 'sqlserver' and page.locator('[name="port"]').input_value() == '1444' and page.locator('[name="kind"]').input_value() == 'listener' and page.locator('[name="database"]').input_value() == 'custom_master')
    page.locator('[name="name"]').fill('Edited SQL fixture')
    page.locator('#targetForm button[type="submit"]').click()
    page.locator('#targetForm').wait_for(state='detached')
    check('SQL Server save retains locked engine and TLS choice', saved[-1]['databaseType'] == 'sqlserver' and saved[-1]['trustServerCertificate'] is True and saved[-1]['port'] == 1444 and saved[-1]['kind'] == 'listener' and saved[-1]['database'] == 'custom_master')
    page.locator('[data-edit-target="fixture-existing-mysql"]').click()
    check('existing MySQL engine chooser is disabled', page.locator('[name="databaseType"]').is_disabled())
    page.locator('[name="databaseType"]').evaluate("element => {element.value='sqlserver';element.dispatchEvent(new Event('change',{bubbles:true}));}")
    check('forced MySQL engine change preserves reference and custom connection', page.locator('[name="databaseType"]').input_value() == 'mysql' and page.locator('[name="credentialRef"]').input_value() == 'fixture-credential' and page.locator('[name="port"]').input_value() == '3307' and page.locator('[name="database"]').input_value() == 'app_meta')
    page.locator('[data-mg="register-for-target"]').click()
    page.locator('#collectorForm').wait_for()
    page.locator('#collectorForm [data-mg="cancel"]').click()
    check('returning from Agent registration preserves locked MySQL draft', page.locator('[name="databaseType"]').is_disabled() and page.locator('[name="databaseType"]').input_value() == 'mysql' and page.locator('[name="credentialRef"]').input_value() == 'fixture-credential' and page.locator('[name="database"]').input_value() == 'app_meta')
    page.locator('[name="name"]').fill('Edited MySQL fixture')
    page.screenshot(path=str(RUNTIME / 'locked-mysql-engine-form.png'), full_page=True)
    page.locator('#targetForm button[type="submit"]').click()
    page.locator('#targetForm').wait_for(state='detached')
    check('disabled MySQL control still serializes its original engine and credential', saved[-1]['databaseType'] == 'mysql' and saved[-1]['credentialRef'] == 'fixture-credential' and saved[-1]['port'] == 3307 and saved[-1]['database'] == 'app_meta' and saved[-1]['trustServerCertificate'] is False)
    page.locator('[data-mg="new-target"]').click()
    check('new target engine chooser remains enabled', page.locator('[name="databaseType"]').is_enabled())
    check('version option explicitly limits MySQL to 8.x', page.locator('[name="databaseType"] option[value="mysql"]').inner_text() == 'MySQL 8.x（8.0.22+，主要验证 8.4）')
    page.locator('[name="name"]').fill('New draft')
    page.locator('[name="databaseType"]').select_option('mysql')
    check('new MySQL target keeps expected defaults and draft', page.locator('[name="port"]').input_value() == '3306' and page.locator('[name="database"]').input_value() == 'information_schema' and page.locator('[name="name"]').input_value() == 'New draft')
    check('MySQL form states 9.x and MariaDB are unsupported', '9.x' in page.locator('#target-mysql-version-help').inner_text() and 'MariaDB' in page.locator('#target-mysql-version-help').inner_text())
    page.locator('[name="databaseType"]').select_option('sqlserver')
    check('new SQL Server target can still switch back normally', page.locator('[name="port"]').input_value() == '1433' and page.locator('[name="database"]').input_value() == 'master')
    page.locator('[data-mg="cancel"]').click()
    page.locator('#sectionTabs [data-page="collectors"]').click()
    check('adapter card explains MySQL 8.x verification scope', 'MySQL 8.x（8.0.22+，主要验证 8.4）' in page.locator('#content').inner_text())
    check('only intercepted fixture saves were made', len(saved) == 2)
    check('no browser JavaScript errors', not errors)
    browser.close()

print(f'{len(checks)} target engine form checks passed')
