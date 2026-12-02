"""Smoke all deployed Portal modules using the fixed localhost demo.

Uses served assets, real authenticated read APIs and UI navigation. Configuration
writes, password/MFA changes, license imports and notification sends are blocked.
Database-specific SQL Server behavior is covered by the separate fixture suites.
"""
import json
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import urlparse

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
    browser = p.chromium.launch(
        executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    errors, server_errors, blocked = [], [], []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.on('response', lambda response: server_errors.append(urlparse(response.url).path)
            if response.status >= 500 else None)

    def guard(route):
        request = route.request
        path = urlparse(request.url).path
        if request.method not in ['GET', 'HEAD'] and path not in ['/api/login', '/api/logout', '/api/access/evaluate']:
            blocked.append(path)
            route.abort()
        else:
            route.continue_()

    page.route('**/api/**', guard)
    check('anonymous snapshot access is rejected', context.request.get('https://localhost:8443/api/snapshot').status == 401)
    page.goto('https://localhost:8443/')
    secret = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secret['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data?.batch && !state.busy')
    check('deployed Portal login and live snapshot load', page.evaluate('() => !state.error'))

    paths = ['/healthz', '/api/session', '/api/snapshot', '/api/history?target=mysql-primary&hours=1',
             '/api/alerts/overview', '/api/alerts', '/api/alerts/rules', '/api/alerts/channels',
             '/api/alerts/deliveries', '/api/alerts/mail-status', '/api/management', '/api/diagnostics',
             '/api/access', '/api/access/audit', '/api/me', '/api/me/sessions', '/api/license',
             '/api/license/audit', '/api/backups?target=mysql-primary', '/api/backups/history?target=mysql-primary']
    for path in paths:
        response = context.request.get('https://localhost:8443' + path)
        check('deployed read API ' + path, response.ok and response.headers.get('content-type', '').startswith('application/json'))
        response.json()

    def visit(name, selector):
        page.locator(selector).click()
        page.wait_for_function('(name) => state.page === name && !state.busy', arg=name)
        page.wait_for_timeout(250)
        check('deployed page ' + name, bool(page.locator('#content').inner_text().strip()) and not errors and not server_errors)

    visit('overview', '.nav [data-page="overview"]')
    visit('inventory', '.nav [data-page="inventory"]')
    visit('backups', '#sectionTabs [data-page="backups"]')
    visit('topology', '.nav [data-page="topology"]')
    visit('performance', '.nav [data-page="performance"]')
    visit('alertHistory', '.nav [data-page="alertHistory"]')
    for tab in ['rules', 'deliveries', 'history']:
        page.locator(f'#sectionTabs [data-alert-section="{tab}"]').click()
        page.wait_for_timeout(250)
        check('deployed alert tab ' + tab, page.locator(f'#sectionTabs [data-alert-section="{tab}"]').get_attribute('class') == 'selected' and not server_errors)
    visit('notifications', '#sectionTabs [data-page="notifications"]')
    visit('alerts', '#sectionTabs [data-page="alerts"]')
    visit('management', '.nav [data-page="management"]')
    visit('collectors', '#sectionTabs [data-page="collectors"]')
    visit('diagnostics', '#sectionTabs [data-page="diagnostics"]')
    visit('access', '.nav [data-page="access"]')
    for tab in ['roles', 'scope', 'audit', 'identity', 'users']:
        page.locator(f'[data-access="tab"][data-id="{tab}"]').click()
        page.wait_for_timeout(250)
        check('deployed access tab ' + tab, page.locator(f'[data-access="tab"][data-id="{tab}"]').get_attribute('aria-selected') == 'true' and not server_errors)
    visit('account', '.topbar [data-page="account"]')
    check('account includes licensing and sessions', page.locator('.license-state').count() == 1 and page.locator('#content').get_by_text('当前登录会话', exact=True).count() == 1)
    page.screenshot(path=str(RUNTIME / 'modules-account-desktop.png'), full_page=True)
    page.set_viewport_size({'width': 390, 'height': 844})
    check('account mobile page has no body overflow', page.evaluate('() => document.documentElement.scrollWidth <= innerWidth + 1'))
    check('no configuration or external notification writes requested', not blocked)
    check('no JavaScript or HTTP server errors across modules', not errors and not server_errors)
    page.locator('#logout').click()
    page.locator('#loginView:not(.hidden)').wait_for()
    check('logout revokes authenticated snapshot access', context.request.get('https://localhost:8443/api/snapshot').status == 401)
    browser.close()

report = {'checked_at': datetime.now(timezone.utc).isoformat(), 'checks': checks, 'passed': len(checks),
          'scope': 'deployed localhost Portal, real read APIs and served assets; no configuration changes'}
(RUNTIME / 'modules-live-validation.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
print(f'{len(checks)} deployed Portal module checks passed', flush=True)
