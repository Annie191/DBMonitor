"""Real faults in the fixed localhost MySQL demo, with recovery in finally.

Requires latest Start-MySqlDemo.ps1 -Initialize, Python Playwright and Edge.
Stops only the replica SQL thread on 23307. A bounded helper locks only the
existing demo probe table and commits one probe increment on primary 23306.
No thresholds, monitoring configuration or historical alerts are rewritten.
"""
import hashlib
import json
import sqlite3
import subprocess
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path
from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / '.local/mysql-demo'
DOTNET = ROOT / '.local/dotnet/dotnet.exe'
DEMO = ROOT / 'tools/DBMonitor.MySqlDemo/bin/Release/net10.0/DBMonitor.MySqlDemo.dll'
TARGET = 'mysql-replica'
THREAD = 'mysql_replication'
LAG = 'mysql_replication_lag'
report = {'started_at': datetime.now(timezone.utc).isoformat(), 'checks': [], 'observations': [], 'cleanup': {}}


def check(name, valid):
    if not valid:
        raise AssertionError(name)
    report['checks'].append(name)
    print('PASS ' + name, flush=True)


def command(name):
    result = subprocess.run([str(DOTNET), str(DEMO), name], cwd=ROOT, capture_output=True, timeout=20)
    if result.returncode:
        raise RuntimeError('Local demo command failed: ' + name)


def conditions():
    with sqlite3.connect('file:' + (RUNTIME / 'portal-state/alerts.db').as_posix() + '?mode=ro', uri=True) as db:
        return {key.split('/', 1)[1]: json.loads(value) for key, value in db.execute(
            "SELECT key,config FROM conditions WHERE key IN (?,?)", (TARGET + '/' + THREAD, TARGET + '/' + LAG))}


def condition_entry(values, rule):
    c = values.get(rule, {})
    return {key: c.get(key) for key in ['lastSample', 'badCount', 'goodCount', 'incidentId']}


for component in ['Agent', 'Receiver', 'Portal']:
    path = ROOT / f'src/DBMonitor.{component}/bin/Release/net10.0/DBMonitor.{component}.dll'
    report.setdefault('binaries_sha256', {})[component] = hashlib.sha256(path.read_bytes()).hexdigest()

lease = uuid.uuid4().hex
lock_process = None
sql_stopped = False
last_logged = None
with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', headless=True)
    context = browser.new_context(ignore_https_errors=True, viewport={'width': 1440, 'height': 1000})
    page = context.new_page()
    errors = []
    page.on('pageerror', lambda error: errors.append(str(error)))
    page.goto('https://localhost:8443/')
    secrets = json.loads((RUNTIME / 'secrets.json').read_text(encoding='utf-8-sig'))
    page.locator('#username').fill('demo')
    page.locator('#password').fill(secrets['portalPassword'])
    page.locator('#loginSubmit').click()
    page.locator('#appView:not(.hidden)').wait_for()
    page.wait_for_function('() => state.data?.batch?.targets?.some(t => t.id === "mysql-replica")')
    api = context.request

    def get(path):
        response = api.get('https://localhost:8443' + path)
        if not response.ok:
            raise RuntimeError('Portal read failed: ' + path)
        return response.json()

    def active(rule):
        return get('/api/alerts?status=active&target=' + TARGET + '&rule=' + rule)['items']

    def observe(phase):
        global last_logged
        snapshot = get('/api/snapshot')
        target = next(t for t in snapshot['batch']['targets'] if t['id'] == TARGET)
        query = next(q for q in target['queries'] if q['name'] == 'mysql_replication')
        row = query['rows'][0]
        cs = conditions()
        result = {'phase': phase, 'observed_at': query.get('observedAt') or target['observedAt'],
                  'io': row.get('Replica_IO_Running'), 'sql': row.get('Replica_SQL_Running'),
                  'lag': row.get('Seconds_Behind_Source'), 'io_errno': row.get('Last_IO_Errno'),
                  'sql_errno': row.get('Last_SQL_Errno'), 'query_status': query['status'],
                  'thread': condition_entry(cs, THREAD), 'delay': condition_entry(cs, LAG)}
        report['observations'].append(result)
        marker = (phase, result['observed_at'], result['thread']['lastSample'], result['delay']['lastSample'])
        if marker != last_logged:
            print(f"OBS {phase}: {result['observed_at']} IO={result['io']} SQL={result['sql']} lag={result['lag']} threadGood={result['thread']['goodCount']} lagGood={result['delay']['goodCount']}", flush=True)
            last_logged = marker
        return result

    def wait_observation(phase, predicate, timeout=80):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            result = observe(phase)
            if predicate(result):
                return result
            page.wait_for_timeout(250)
        raise AssertionError('Timed out: ' + phase)

    def healthy(o):
        return o['io'] == o['sql'] == 'Yes' and isinstance(o['lag'], (int, float)) and o['lag'] == 0

    def verify_recovery(rule, incident_id, phase):
        first = wait_observation(phase + '-first-healthy', lambda o: healthy(o) and o['thread' if rule == THREAD else 'delay']['goodCount'] == 1)
        key = 'thread' if rule == THREAD else 'delay'
        first_sample = first[key]['lastSample']
        check(phase + ' first healthy sample keeps incident active', get('/api/alerts/' + incident_id)['incident']['resolved_at'] is None)
        second = wait_observation(phase + '-second-healthy', lambda o: healthy(o) and o[key]['lastSample'] != first_sample and o[key]['incidentId'] is None)
        detail = get('/api/alerts/' + incident_id)
        events = [e for e in detail['events'] if e['kind'] == 'resolved']
        check(phase + ' resolves on a distinct second healthy sample', bool(detail['incident']['resolved_at']) and len(events) == 1 and second[key]['lastSample'] != first_sample)
        report.setdefault('recoveries', []).append({'rule': rule, 'incident': incident_id, 'first_sample': first_sample,
                                                    'second_sample': second[key]['lastSample'], 'resolved_at': detail['incident']['resolved_at']})

    try:
        rules = get('/api/alerts/rules')
        configured = {r['id']: r for r in rules if r['id'] in [THREAD, LAG]}
        report['rules'] = configured
        check('real rules enabled with two healthy samples required for recovery', all(configured[r]['enabled'] and configured[r]['recoverySamples'] == 2 for r in [THREAD, LAG]))
        threshold = configured[LAG]['threshold']
        check('configured lag threshold fits bounded local fault test', 0 <= threshold <= 90)
        baseline = wait_observation('baseline', lambda o: healthy(o) and not active(THREAD) and not active(LAG))
        check('real replica baseline healthy with no active replication alerts', healthy(baseline))
        command('stop-sql')
        sql_stopped = True
        stopped = wait_observation('stopped', lambda o: o['sql'] == 'No' and o['lag'] is None and bool(active(THREAD)))
        incident = active(THREAD)[0]
        check('STOP SQL_THREAD triggers real thread incident with unknown lag detail', '延迟=未知' in incident['detail'])
        first_stopped_sample = stopped['delay']['lastSample']
        wait_observation('stopped-second-observation', lambda o: o['sql'] == 'No' and o['delay']['lastSample'] != first_stopped_sample and o['delay']['goodCount'] == 0 and o['delay']['badCount'] == 0)
        check('two real stopped-thread samples never trigger lag incident', not active(LAG))
        page.locator('.nav [data-page="alertHistory"]').click()
        page.locator('#sectionTabs [data-page="alerts"]').click()
        page.locator('#engineFilter').select_option('mysql')
        page.locator('#refresh').click()
        page.locator('[data-check-rule="mysql_replication"]').wait_for()
        check('current checks show server thread incident once', page.locator('[data-check-rule="mysql_replication"]').count() == 1)
        page.screenshot(path=str(RUNTIME / 'live-thread-stopped.png'), full_page=True)
        command('resume-sql')
        sql_stopped = False
        verify_recovery(THREAD, incident['id'], 'thread-recovery')
        check('thread recovery leaves lag incident absent', not active(LAG))

        lock_process = subprocess.Popen([str(DOTNET), str(DEMO), 'hold-replica-lock', lease], cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        ready = RUNTIME / ('lock-' + lease + '.ready')
        deadline = time.monotonic() + 15
        while not ready.exists() and time.monotonic() < deadline and lock_process.poll() is None:
            page.wait_for_timeout(250)
        check('real bounded replica probe lock is ready', ready.exists())
        delayed = wait_observation('real-delay', lambda o: o['io'] == o['sql'] == 'Yes' and isinstance(o['lag'], (int, float)) and o['lag'] > threshold and bool(active(LAG)), timeout=150)
        lag_incident = active(LAG)[0]
        check('healthy threads and real delay trigger only lag rule', not active(THREAD) and delayed['delay']['badCount'] >= configured[LAG]['triggerSamples'])
        page.locator('#refresh').click()
        page.locator('[data-check-rule="mysql_replication_lag"]').wait_for()
        check('current checks display server lag incident without client threshold comparison', page.locator('[data-check-rule="mysql_replication_lag"]').count() == 1 and page.locator('[data-check-rule="mysql_replication_lag"]').get_attribute('data-check-incident') == lag_incident['id'])
        page.screenshot(path=str(RUNTIME / 'live-lag-active.png'), full_page=True)
        page.locator('.nav [data-page="overview"]').click()
        page.locator('#refresh').click()
        page.locator('[data-attention-row="mysql-replica"]').wait_for()
        check('MySQL homepage exposes active lag incident', 'MySQL 复制延迟偏高' in page.locator('[data-attention-row="mysql-replica"]').inner_text())
        page.screenshot(path=str(RUNTIME / 'live-lag-homepage.png'), full_page=True)
        (RUNTIME / ('lock-' + lease + '.release')).write_text('release', encoding='ascii')
        lock_process.wait(timeout=10)
        check('replica probe lock released', lock_process.returncode == 0)
        lock_process = None
        command('stop-sql')
        sql_stopped = True
        unknown = wait_observation('active-lag-unknown', lambda o: o['sql'] == 'No' and o['lag'] is None and o['delay']['goodCount'] == 0 and o['delay']['badCount'] == 0)
        unknown_sample = unknown['delay']['lastSample']
        wait_observation('active-lag-second-unknown', lambda o: o['sql'] == 'No' and o['delay']['lastSample'] != unknown_sample and o['delay']['goodCount'] == 0)
        check('UNKNOWN never resolves an existing real lag incident', get('/api/alerts/' + lag_incident['id'])['incident']['resolved_at'] is None)
        command('resume-sql')
        sql_stopped = False
        verify_recovery(LAG, lag_incident['id'], 'lag-recovery')
        wait_observation('final-healthy', lambda o: healthy(o) and not active(THREAD) and not active(LAG))
        check('final real replica healthy with both alerts recovered', not active(THREAD) and not active(LAG))
        page.locator('.nav [data-page="alertHistory"]').click()
        page.locator('#sectionTabs [data-page="alerts"]').click()
        page.locator('#refresh').click()
        page.wait_for_function('() => !issues().some(p => p.incidentId && ["mysql_replication", "mysql_replication_lag"].includes(p.ruleId))')
        check('resolved replication incidents disappear from current checks', page.locator('[data-check-incident]:not([data-check-incident=""])').count() == 0)
        check('live fault exercise has no browser JavaScript errors', not errors)
        report['passed'] = True
    except Exception as error:
        report['passed'] = False
        report['failure'] = str(error)
        raise
    finally:
        if lock_process is not None:
            (RUNTIME / ('lock-' + lease + '.release')).write_text('release', encoding='ascii')
            try:
                lock_process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                lock_process.terminate()  # Closing the dedicated connection releases its table lock.
                lock_process.wait(timeout=10)
            report['cleanup']['lock_released'] = lock_process.returncode == 0
        if sql_stopped:
            command('resume-sql')
        report['cleanup']['sql_thread_started'] = True
        report['ended_at'] = datetime.now(timezone.utc).isoformat()
        report['check_count'] = len(report['checks'])
        (RUNTIME / 'replication-live-validation.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        browser.close()

print(f"{len(report['checks'])} real MySQL replication checks passed", flush=True)
