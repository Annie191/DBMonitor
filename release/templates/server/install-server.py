#!/usr/bin/env python3
"""DB Monitor first installation. Python standard library only; no downloads."""
import argparse
import base64
import ctypes.util
import datetime as dt
import getpass
import grp
import hashlib
import http.client
import ipaddress
import json
import os
from pathlib import Path
import platform
import pwd
import re
import secrets
import shutil
import socket
import ssl
import stat
import subprocess
import sys
import time

PACKAGE = Path(__file__).resolve().parent
RELEASE = json.loads((PACKAGE/'RELEASE.json').read_text(encoding='utf-8'))
VERSION = RELEASE['version']

def run(*args, user=None, environment=None):
    command = [str(x) for x in args]
    if environment:
        command = ['env', *[k+'='+str(v) for k,v in environment.items()], *command]
    if user:
        command = ['runuser','-u',user,'--',*command]
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError('Command failed: '+str(args[0])+'\n'+result.stderr[-4000:])
    return result.stdout.strip()

def verify_package():
    manifest = json.loads((PACKAGE/'SHA256SUMS.json').read_text())
    if manifest['version'] != VERSION:
        raise ValueError('Release version mismatch')
    for name, expected in manifest['files'].items():
        relative = Path(name)
        if relative.is_absolute() or '..' in relative.parts:
            raise ValueError('Unsafe package member')
        path = PACKAGE/relative
        if not path.is_file() or path.is_symlink():
            raise ValueError('Package checksum mismatch: '+name)
        with path.open('rb') as stream:
            if hashlib.file_digest(stream,'sha256').hexdigest()!=expected: raise ValueError('Package checksum mismatch: '+name)

def owner(path, user, group, mode):
    os.chown(path, pwd.getpwnam(user).pw_uid if isinstance(user,str) else user, grp.getgrnam(group).gr_gid)
    os.chmod(path,mode)

def write_json(path, value, user, group):
    path.write_text(json.dumps(value,indent=2)+'\n',encoding='utf-8')
    owner(path,user,group,0o600)

def create_identity(name, group):
    try:
        account = pwd.getpwnam(name)
        if account.pw_uid >= 1000 or account.pw_gid != grp.getgrnam(group).gr_gid or account.pw_shell not in ('/usr/sbin/nologin','/sbin/nologin'):
            raise ValueError('Existing account is unsuitable: '+name)
    except KeyError:
        run('useradd','--system','--gid',group,'--no-create-home','--home-dir','/nonexistent','--shell','/usr/sbin/nologin',name)

def health(host, port, certificate, component):
    context = ssl.create_default_context(cafile=str(certificate))
    context.verify_flags |= ssl.VERIFY_X509_PARTIAL_CHAIN
    with context.wrap_socket(socket.create_connection(('127.0.0.1',port),timeout=3),server_hostname=host) as connection:
        connection.sendall(('GET /healthz HTTP/1.1\r\nHost: '+host+'\r\nConnection: close\r\n\r\n').encode())
        response = http.client.HTTPResponse(connection); response.begin()
        if response.status != 200 or json.loads(response.read())['version'] != RELEASE['components'][component]:
            raise RuntimeError('Health check failed on port '+str(port))

def main():
    parser = argparse.ArgumentParser(description='DB Monitor offline first installation; root required. Existing installations are never reset.')
    parser.add_argument('--server-host',required=True,help='Client-visible DNS name or IPv4 address, without scheme or port')
    parser.add_argument('--tls-cert',type=Path);parser.add_argument('--tls-key',type=Path)
    parser.add_argument('--self-signed',action='store_true',help='Generate a new local self-signed certificate; clients must verify/trust it')
    parser.add_argument('--admin-user',default='admin');parser.add_argument('--admin-password-file',type=Path,help='Optional unattended password file; mode 0600/0400, never a command-line password')
    parser.add_argument('--portal-port',type=int,default=8443);parser.add_argument('--receiver-port',type=int,default=10081)
    parser.add_argument('--app-dir',type=Path,default=Path('/opt/dbmonitor'))
    parser.add_argument('--config-dir',type=Path,default=Path('/etc/dbmonitor'))
    parser.add_argument('--data-dir',type=Path,default=Path('/var/lib/dbmonitor'))
    parser.add_argument('--service-prefix',default='dbmonitor')
    parser.add_argument('--listen-address',choices=['0.0.0.0','127.0.0.1'],default='0.0.0.0')
    args = parser.parse_args()
    if os.getuid()!=0: raise ValueError('Run with sudo/root')
    os.umask(0o077)
    release = platform.freedesktop_os_release()
    if release.get('ID')!='ubuntu' or release.get('VERSION_ID')!='24.04' or platform.machine()!='x86_64':
        raise ValueError('This server package targets Ubuntu 24.04 LTS x86_64')
    if not Path('/run/systemd/system').exists(): raise ValueError('systemd must be running')
    for binary in ('openssl','systemctl','runuser','useradd','groupadd','ldd'):
        if not shutil.which(binary): raise ValueError('Missing OS prerequisite: '+binary)
    for library in ('icuuc','ssl','z','stdc++'):
        if not ctypes.util.find_library(library): raise ValueError('Missing OS library: '+library+'; prepare dependencies using the installation guide')
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9.-]{0,252}',args.server_host) or '..' in args.server_host:
        raise ValueError('Use a DNS name or IPv4 address for --server-host')
    if not re.fullmatch(r'[a-z][a-z0-9-]{0,17}',args.service_prefix): raise ValueError('Invalid service prefix')
    if not re.fullmatch(r'[a-zA-Z0-9][a-zA-Z0-9._-]{2,63}',args.admin_user): raise ValueError('Administrator username must be 3-64 characters')
    if args.portal_port==args.receiver_port or any(p<1024 or p>65535 for p in (args.portal_port,args.receiver_port)): raise ValueError('Use two different unprivileged TCP ports')
    for port in (args.portal_port,args.receiver_port):
        with socket.socket() as probe: probe.bind((args.listen_address,port))
    roots = [args.app_dir,args.config_dir,args.data_dir]
    for path in roots:
        if not re.fullmatch(r'/[A-Za-z0-9._/-]+',str(path)): raise ValueError('Installation paths must use simple ASCII characters without spaces')
        if not path.is_absolute() or len(path.parts)<3 or path.exists() or path.is_symlink(): raise ValueError('A new dedicated absolute directory is required: '+str(path))
        if path.parent.resolve()!=path.parent or not path.parent.is_dir(): raise ValueError('Parent must exist without symlink indirection: '+str(path))
    if any(a==b or a in b.parents or b in a.parents for i,a in enumerate(roots) for b in roots[i+1:]): raise ValueError('Application, configuration and data directories must be separate')
    verify_package()
    if shutil.disk_usage(args.data_dir.parent).free < 5*1024**3: raise ValueError('At least 5 GiB free space is required to install; see capacity planning before enabling targets')
    for component in ('portal','receiver'):
        for library in ('libcoreclr.so','libSystem.Native.so','libe_sqlite3.so'):
            file=PACKAGE/'app'/component/library
            if file.exists() and 'not found' in run('ldd',file): raise ValueError('Unresolved native dependency: '+str(file))
    if args.self_signed == bool(args.tls_cert or args.tls_key) or not args.self_signed and not(args.tls_cert and args.tls_key):
        raise ValueError('Choose --self-signed OR both --tls-cert and --tls-key')
    if not args.self_signed:
        for path in (args.tls_cert,args.tls_key):
            if not path.is_file(): raise ValueError('TLS input file is missing: '+str(path))
        run('openssl','x509','-in',args.tls_cert,'-noout','-checkend','86400')
        try: ipaddress.ip_address(args.server_host);check='-checkip'
        except ValueError: check='-checkhost'
        run('openssl','x509','-in',args.tls_cert,'-noout',check,args.server_host)
        if run('openssl','x509','-in',args.tls_cert,'-pubkey','-noout') != run('openssl','pkey','-in',args.tls_key,'-passin','pass:','-pubout'):
            raise ValueError('TLS certificate/private key do not match; use a service-readable unencrypted TLS key protected by filesystem permissions')
    if args.admin_password_file:
        if stat.S_IMODE(args.admin_password_file.stat().st_mode)&0o077: raise ValueError('Password file must be mode 0600 or 0400')
        password=args.admin_password_file.read_text(encoding='utf-8').rstrip('\r\n')
    else:
        password=getpass.getpass('Initial administrator password (12-128 characters): ')
        if password!=getpass.getpass('Confirm password: '): raise ValueError('Passwords do not match')
    if not 12<=len(password)<=128: raise ValueError('Password must contain 12-128 characters')
    prefix=args.service_prefix;group=prefix+'-data';portal_user=prefix+'-portal';receiver_user=prefix+'-receiver'
    for unit in (prefix+'-portal',prefix+'-receiver'):
        if Path('/etc/systemd/system/'+unit+'.service').exists(): raise ValueError('Service already installed: '+unit)
    try: grp.getgrnam(group)
    except KeyError: run('groupadd','--system',group)
    create_identity(portal_user,group);create_identity(receiver_user,group)
    for path in roots: path.mkdir(mode=0o710);owner(path,0,group,0o710)
    for component,user in (('portal',portal_user),('receiver',receiver_user)):
        app=args.app_dir/component;shutil.copytree(PACKAGE/'app'/component,app)
        for file in [app,*app.rglob('*')]: owner(file,0,group,0o750 if file.is_dir() or file.name in ('DBMonitor.Portal','DBMonitor.Receiver') else 0o640)
        for path in (args.config_dir/component,args.data_dir/component): path.mkdir();owner(path,user,group,0o700 if component=='portal' or path.parent==args.config_dir else 0o2770)
    control=args.data_dir/'control';control.mkdir();owner(control,portal_user,group,0o2770)
    certificate=args.config_dir/'portal/server.crt';private_key=args.config_dir/'portal/server.key'
    if args.self_signed:
        try:ipaddress.ip_address(args.server_host);san='IP:'+args.server_host
        except ValueError:san='DNS:'+args.server_host
        run('openssl','req','-x509','-newkey','rsa:3072','-sha256','-nodes','-days','365','-keyout',private_key,'-out',certificate,'-subj','/CN='+args.server_host,'-addext','subjectAltName='+san)
    else:
        shutil.copyfile(args.tls_cert,certificate);shutil.copyfile(args.tls_key,private_key)
    for name in ('server.crt','server.key'):
        owner(args.config_dir/'portal'/name,portal_user,group,0o600)
        shutil.copyfile(args.config_dir/'portal'/name,args.config_dir/'receiver'/name);owner(args.config_dir/'receiver'/name,receiver_user,group,0o600)
    fingerprint=run('openssl','x509','-in',certificate,'-noout','-fingerprint','-sha256').split('=')[1].replace(':','').lower()
    receiver_url='https://'+args.server_host+':'+str(args.receiver_port)
    token=args.config_dir/'receiver/read.token';token.write_text(secrets.token_hex(32));owner(token,receiver_user,group,0o600)
    database=args.data_dir/'receiver/metrics.db';control_db=control/'control.db'
    receiver_config={'databasePath':str(database),'readTokenFile':str(token),'collectors':[],'controlDatabasePath':str(control_db)}
    salt=secrets.token_bytes(32);iterations=600000
    portal_config={'databasePath':str(database),'stateDirectory':str(args.data_dir/'portal'),'collectorId':'managed-fleet','username':args.admin_user,'passwordHash':base64.b64encode(hashlib.pbkdf2_hmac('sha256',password.encode(),salt,iterations,32)).decode(),'passwordSalt':base64.b64encode(salt).decode(),'passwordIterations':iterations,'targets':[],'controlDatabasePath':str(control_db),'receiverUrl':receiver_url,'receiverCertificateSha256':fingerprint}
    password=None
    write_json(args.config_dir/'receiver/receiver.json',receiver_config,receiver_user,group)
    write_json(args.config_dir/'portal/portal.json',portal_config,portal_user,group)
    run(args.app_dir/'receiver/DBMonitor.Receiver','--initialize-storage',user=receiver_user,environment={'DBMONITOR_RECEIVER_CONFIG':args.config_dir/'receiver/receiver.json'})
    owner(database,receiver_user,group,0o660);owner(control_db,portal_user,group,0o660)
    env={'DBMONITOR_PORTAL_CONFIG':args.config_dir/'portal/portal.json'}
    run(args.app_dir/'portal/DBMonitor.Portal','--initialize-license',user=portal_user,environment=env)
    owner(control/'license-installation.pem',portal_user,group,0o640)
    run(args.app_dir/'portal/DBMonitor.Portal','--initialize-access',user=portal_user,environment=env)
    # AccessStore migrates the legacy bootstrap hash once; remove the redundant copy after initialization.
    portal_config.update({'username':'','passwordHash':'','passwordSalt':'','passwordIterations':0})
    write_json(args.config_dir/'portal/portal.json',portal_config,portal_user,group)
    distributions=args.data_dir/'portal/distributions';distributions.mkdir();owner(distributions,portal_user,group,0o700)
    for name in ('windows-agent.zip','onboarding.md'):
        shutil.copyfile(PACKAGE/'distributions'/name,distributions/name);owner(distributions/name,portal_user,group,0o600)
    units=[]
    for component,user,port,exe in (('portal',portal_user,args.portal_port,'DBMonitor.Portal'),('receiver',receiver_user,args.receiver_port,'DBMonitor.Receiver')):
        unit=prefix+'-'+component;units.append(unit+'.service')
        config=args.config_dir/component;data=args.data_dir/component
        text=f'''[Unit]
Description=DB Monitor {component}
After=network-online.target
Wants=network-online.target
StartLimitIntervalSec=120
StartLimitBurst=5

[Service]
Type=simple
User={user}
Group={group}
WorkingDirectory={args.app_dir/component}
ExecStart={args.app_dir/component/exe} --urls https://{args.listen_address}:{port}
Environment=DBMONITOR_{component.upper()}_CONFIG={config/(component+'.json')}
Environment=ASPNETCORE_Kestrel__Certificates__Default__Path={config/'server.crt'}
Environment=ASPNETCORE_Kestrel__Certificates__Default__KeyPath={config/'server.key'}
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
UMask={'0077' if component=='portal' else '0007'}
Restart=on-failure
RestartSec=5
TimeoutStopSec=45
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=read-only
ReadWritePaths={data} {control}
RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX
{'InaccessiblePaths='+str(args.config_dir/'portal')+' '+str(args.data_dir/'portal') if component=='receiver' else ''}

[Install]
WantedBy=multi-user.target
'''
        path=Path('/etc/systemd/system/'+unit+'.service');path.write_text(text);path.chmod(0o644)
    metadata={'version':VERSION,'installedAtUtc':dt.datetime.now(dt.timezone.utc).isoformat(),'appDirectory':str(args.app_dir),'configDirectory':str(args.config_dir),'dataDirectory':str(args.data_dir),'servicePrefix':prefix,'units':units,'portalUrl':'https://'+args.server_host+':'+str(args.portal_port),'receiverUrl':receiver_url,'certificateSha256':fingerprint,'selfSigned':args.self_signed}
    write_json(args.config_dir/'installation.json',metadata,0,group)
    shutil.copyfile(PACKAGE/'NOTICE.txt',args.app_dir/'NOTICE.txt')
    run('systemctl','daemon-reload');run('systemctl','enable',*units);run('systemctl','start',prefix+'-receiver.service',prefix+'-portal.service')
    for attempt in range(30):
        try:
            health(args.server_host,args.receiver_port,certificate,'receiver');health(args.server_host,args.portal_port,certificate,'portal');break
        except (OSError,ValueError,RuntimeError,http.client.HTTPException):
            if attempt==29: raise RuntimeError('Services were installed but health checks failed; inspect journalctl. Preserve configuration and license identity; do not rerun initialization.')
            time.sleep(1)
    print('Installation complete. '+metadata['portalUrl'])
    print('Receiver: '+receiver_url)
    print('Certificate SHA-256: '+fingerprint)
    print('Administrator: '+args.admin_user+' (password is not printed)')
    print('One calendar month trial initialized; no SQL targets or agents are registered yet.')
    print('Configure firewall/DNS, then create an enrollment code in Portal.')

if __name__=='__main__':
    try: main()
    except Exception as error:
        print('INSTALLATION STOPPED: '+str(error),file=sys.stderr)
        print('Existing/partially installed data is preserved. Do not delete license state or repeat initialization to retry.',file=sys.stderr)
        sys.exit(1)
