#!/usr/bin/env python3
"""Uninstall a supported recorded deployment. Preserve private state unless --purge is explicit."""
import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import stat
import subprocess
import sys

SYSTEM_ROOTS = {'/','/opt','/etc','/var','/var/lib','/var/log','/usr','/usr/local','/home','/root','/srv','/mnt','/media','/tmp','/run','/boot','/dev','/proc','/sys'}
RECEIPT = 'uninstall-state.json'

def run(*args):
    result = subprocess.run([str(x) for x in args],capture_output=True,text=True)
    if result.returncode:
        raise RuntimeError(str(args[0])+' failed: '+result.stderr[-2000:])
    return result.stdout

def safe_root(value):
    path=Path(value)
    if not path.is_absolute() or path.resolve()!=path or str(path) in SYSTEM_ROOTS or len(path.parts)<3:
        raise ValueError('Unsafe installation directory: '+str(path))
    for part in [path,*path.parents]:
        if part.is_symlink():raise ValueError('Symlink in installation path: '+str(part))
    if path.exists() and (not path.is_dir() or path.stat().st_uid!=0 or path.stat().st_mode & 0o022):
        raise ValueError('Installation root must be a root-owned, non-writable directory: '+str(path))
    return path

def protected_json(path):
    if path.is_symlink() or not path.is_file():raise ValueError('Missing regular metadata file: '+str(path))
    value=path.stat()
    if value.st_uid!=0 or value.st_mode & 0o022 or value.st_size>262144:
        raise ValueError('Installation metadata must be root-owned and protected: '+str(path))
    result=json.loads(path.read_text(encoding='utf-8'))
    if not isinstance(result,dict):raise ValueError('Invalid metadata object')
    return result

def mounted_paths():
    def decode(value):return re.sub(r'\\([0-7]{3})',lambda m:chr(int(m[1],8)),value)
    return [Path(decode(line.split()[4])) for line in Path('/proc/self/mountinfo').read_text().splitlines()]

def safe_tree(path):
    safe_root(str(path))
    if not path.exists():return
    if any(m==path or path in m.parents for m in mounted_paths()):
        raise ValueError('Mounted filesystem inside removal target: '+str(path))
    for directory,dirs,files in os.walk(path,followlinks=False):
        for name in dirs+files:
            child=Path(directory)/name;mode=child.lstat().st_mode
            if stat.S_ISLNK(mode) or not(stat.S_ISDIR(mode) or stat.S_ISREG(mode)):
                raise ValueError('Symlink or special file inside removal target: '+str(child))

def unit_text(path,component,info,roots):
    if path.is_symlink() or not path.is_file() or path.stat().st_uid!=0 or path.stat().st_mode & 0o022:
        raise ValueError('Unexpected systemd unit file: '+str(path))
    text=path.read_text();fields={}
    for line in text.splitlines():
        if '=' in line and not line.startswith(('#',';')):
            name,value=line.split('=',1);fields.setdefault(name,[]).append(value.strip())
    prefix=info['servicePrefix'];exe=roots['app']/component/('DBMonitor.'+component.capitalize())
    if fields.get('User')!=[prefix+'-'+component] or fields.get('Group')!=[prefix+'-data'] or fields.get('WorkingDirectory')!=[str(exe.parent)]:
        raise ValueError('Unit identity/path differs from the recorded installation: '+path.name)
    if len(fields.get('ExecStart',[]))!=1 or shlex.split(fields['ExecStart'][0])[0]!=str(exe):
        raise ValueError('Unit executable differs from the recorded installation: '+path.name)
    expected='DBMONITOR_'+component.upper()+'_CONFIG='+str(roots['config']/component/(component+'.json'))
    if expected not in fields.get('Environment',[]):raise ValueError('Unit configuration path differs: '+path.name)
    return text

def supported_versions():
    release=json.loads((Path(__file__).resolve().parent/'RELEASE.json').read_text(encoding='utf-8'))
    return set(release['upgradeFrom']+[release['version']])

def plan(metadata,purge=False):
    metadata=Path(os.path.abspath(metadata))
    info=protected_json(metadata)
    if info.get('version') not in supported_versions() or not re.fullmatch(r'[a-z][a-z0-9-]{0,17}',info.get('servicePrefix','')):
        raise ValueError('Installation version is not supported by this package')
    roots={k:safe_root(info[v]) for k,v in [('app','appDirectory'),('config','configDirectory'),('data','dataDirectory')]}
    if metadata!=roots['config']/'installation.json':raise ValueError('Metadata must be inside its recorded configuration directory')
    values=list(roots.values())
    if any(a==b or a in b.parents or b in a.parents for i,a in enumerate(values) for b in values[i+1:]):
        raise ValueError('Installation directories overlap')
    units=[info['servicePrefix']+'-'+part+'.service' for part in ('portal','receiver')]
    if info.get('units')!=units:raise ValueError('Unexpected recorded services')
    fingerprint=hashlib.sha256(json.dumps(info,sort_keys=True).encode()).hexdigest()
    receipt_path=roots['config']/RECEIPT
    receipt=protected_json(receipt_path) if receipt_path.exists() else None
    if receipt and (receipt.get('product')!='DBMonitor' or receipt.get('metadataHash')!=fingerprint):
        raise ValueError('Uninstall receipt belongs to another installation')
    if not roots['app'].exists() and not receipt:raise ValueError('Application missing without uninstall receipt; review partial installation manually')
    if roots['app'].exists():
        allowed={'portal','receiver','NOTICE.txt'}
        if any(x.name not in allowed for x in roots['app'].iterdir()):raise ValueError('Unexpected top-level application files; preserve and review them first')
        if not receipt:
            for component in ('portal','receiver'):
                binary=roots['app']/component/('DBMonitor.'+component.capitalize())
                if not binary.is_file() or not binary.with_suffix(binary.suffix+'.dll').is_file():
                    raise ValueError('Missing product application marker: '+str(binary))
    # Ensure all state is in the recorded roots. Never chase external database/token paths.
    portal=json.loads((roots['config']/'portal/portal.json').read_text())
    receiver=json.loads((roots['config']/'receiver/receiver.json').read_text())
    expected={'databasePath':str(roots['data']/'receiver/metrics.db'),'controlDatabasePath':str(roots['data']/'control/control.db')}
    if any(portal.get(k)!=v or receiver.get(k)!=v for k,v in expected.items()) or portal.get('stateDirectory')!=str(roots['data']/'portal') or receiver.get('readTokenFile')!=str(roots['config']/'receiver/read.token'):
        raise ValueError('External/custom state paths detected; automatic uninstall is not supported')
    remove=[roots['app']]+([roots['data'],roots['config']] if purge else [])
    for path in remove:
        safe_tree(path)
        if path==Path(__file__).resolve() or path in Path(__file__).resolve().parents or path==Path.cwd() or path in Path.cwd().parents:
            raise ValueError('Run the uninstaller from an extracted package outside the installation')
    if purge:
        allowed={'config':{'portal','receiver','installation.json',RECEIPT},'data':{'portal','receiver','control'}}
        for key,names in allowed.items():
            if roots[key].exists() and any(p.name not in names for p in roots[key].iterdir()):
                raise ValueError('Unexpected top-level '+key+' contents; review before purge')
    saved_units={};present=[]
    for component,unit in zip(('portal','receiver'),units):
        path=Path('/etc/systemd/system')/unit
        properties=dict(line.split('=',1) for line in run('systemctl','show',unit,'--property=FragmentPath,DropInPaths,LoadState').splitlines() if '=' in line)
        if properties.get('DropInPaths'):raise ValueError('Unit has local overrides; review manually: '+unit)
        fragment=properties.get('FragmentPath','')
        if fragment and fragment!=str(path):raise ValueError('Unexpected unit location: '+fragment)
        if path.exists() or path.is_symlink():
            saved_units[unit]=unit_text(path,component,info,roots);present.append(unit)
        elif properties.get('LoadState') not in ('not-found',''):raise ValueError('Loaded unit file is missing; review manually: '+unit)
    return dict(info=info,roots=roots,remove=remove,units=units,present=present,saved=saved_units,
                receipt=receipt,receiptPath=receipt_path,metadataHash=fingerprint)

def write_receipt(p,stage):
    saved={**(p['receipt'] or {}).get('savedUnits',{}),**p['saved']}
    value={'product':'DBMonitor','version':p['info']['version'],'metadataHash':p['metadataHash'],'stage':stage,
           'timeUtc':dt.datetime.now(dt.timezone.utc).isoformat(),'savedUnits':saved}
    path=p['receiptPath'];temporary=path.with_name(path.name+'.tmp')
    with temporary.open('x',encoding='utf-8') as stream:
        os.chmod(temporary,0o600);json.dump(value,stream,indent=2);stream.flush();os.fsync(stream.fileno())
    temporary.replace(path)

def running_applications(root):
    expected={root/c/('DBMonitor.'+c.capitalize()) for c in ('portal','receiver')};pids=[]
    for process in Path('/proc').iterdir():
        if not process.name.isdigit():continue
        try:
            if Path(os.readlink(process/'exe').removesuffix(' (deleted)')) in expected:pids.append(process.name)
        except (FileNotFoundError,PermissionError,ProcessLookupError):pass
    return pids

def main():
    parser=argparse.ArgumentParser(description='Remove DB Monitor services and program files; keep configuration/data by default.')
    parser.add_argument('--installation',type=Path,default=Path('/etc/dbmonitor/installation.json'))
    parser.add_argument('--dry-run',action='store_true',help='Validate and print the plan without changing anything')
    parser.add_argument('--purge',action='store_true',help='Also delete recorded configuration, history, logs, tokens and installation/license identity')
    parser.add_argument('--confirm-purge',help='Required for deletion of private state: exact recorded service prefix')
    args=parser.parse_args()
    if os.getuid()!=0:raise ValueError('Run with sudo/root')
    if not Path('/run/systemd/system').exists():raise ValueError('systemd is required')
    os.umask(0o077)
    p=plan(args.installation,args.purge);prefix=p['info']['servicePrefix']
    print('Services to remove: '+', '.join(p['present'] or ['already absent']))
    for path in p['remove']:print('Remove directory: '+str(path))
    if not args.purge:
        print('Keep configuration: '+str(p['roots']['config']))
        print('Keep data, logs and license identity: '+str(p['roots']['data']))
    else:print('PURGE permanently removes local history, credentials and installation/license identity. Back up first.')
    print('Service accounts, system journal, firewall, external backups and monitored databases are not removed.')
    if args.dry_run:print('Dry run complete. No changes made.');return
    if args.purge and args.confirm_purge!=prefix:raise ValueError('For purge supply --confirm-purge '+prefix)
    write_receipt(p,'planned')
    for unit in p['present']:
        run('systemctl','stop',unit)
        properties=dict(line.split('=',1) for line in run('systemctl','show',unit,'--property=ActiveState,MainPID').splitlines() if '=' in line)
        if properties.get('ActiveState') not in ('inactive','failed') or properties.get('MainPID')!='0':raise RuntimeError('Service is still running: '+unit)
    pids=running_applications(p['roots']['app'])
    if pids:raise RuntimeError('Application still running outside stopped services; PID '+', '.join(pids))
    for unit in p['present']:
        run('systemctl','disable',unit)
        path=Path('/etc/systemd/system')/unit
        if path.is_symlink() or path.read_text()!=p['saved'][unit]:raise ValueError('Unit changed during uninstall: '+unit)
        path.unlink()
    run('systemctl','daemon-reload')
    write_receipt(p,'services_removed')
    for path in p['remove']:
        safe_tree(path)
        if path.exists():shutil.rmtree(path)
    if not args.purge:write_receipt(p,'uninstalled_data_retained')
    print('Uninstall complete. '+('Private state removed.' if args.purge else 'Private state retained; restore services/applications before reusing it.'))

if __name__=='__main__':
    try:main()
    except Exception as error:
        print('UNINSTALL STOPPED: '+str(error),file=sys.stderr)
        print('No unrelated installation is selected automatically. Preserve remaining state and inspect the error before retrying.',file=sys.stderr)
        sys.exit(1)
