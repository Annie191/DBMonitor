"""Versioned, allowlisted delivery. Never writes to the retained v1.1 release.

stage publishes into .local; pack creates candidates; finalize verifies and freezes them.
"""
import argparse
import hashlib
import json
import re
from pathlib import Path
import shutil
import subprocess
import tarfile
import xml.etree.ElementTree as ET
import zipfile

ROOT=Path(__file__).resolve().parents[1]
PROPS={node.tag:node.text for node in ET.parse(ROOT/'release/Version.props').getroot().find('PropertyGroup')}
VERSION=PROPS['DBMonitorReleaseVersion']
RELEASE=dict(product='DB Monitor',version=VERSION,releaseDate=PROPS['DBMonitorReleaseDate'],
             components=dict(portal=PROPS['DBMonitorPortalVersion'],receiver=PROPS['DBMonitorReceiverVersion'],windowsAgent=PROPS['DBMonitorAgentVersion']),
             upgradeFrom=PROPS['DBMonitorUpgradeFrom'].split(';'),protocolSchemaVersion=1,samplingVersion=1,databaseLogVersion=1,
             upgradeOrder=['portal and receiver together','windowsAgent'],productionDeployment='not performed')
if PROPS.get('DBMonitorReleaseNotesFile'):
    notes=json.loads((ROOT/PROPS['DBMonitorReleaseNotesFile']).read_text(encoding='utf-8'))
    if notes['version']!=VERSION:raise ValueError('Release notes version mismatch')
    RELEASE.update({k:notes[k] for k in ('knownIssues','resolvedIssues','dataMigration','migrationNotes','rollbackNotes') if k in notes})
STAGE=ROOT/'.local/release-staging'/VERSION
OUT=ROOT/'artifacts'/('DBMonitor-v'+VERSION)
HISTORY=ROOT/'release/history'/(VERSION+'.json')
TEMPLATE=ROOT/'release/templates'
GUIDE=ROOT/PROPS['DBMonitorGuideFile']
GUIDE_NAME=PROPS['DBMonitorGuideName']

def digest(path):
    with path.open('rb') as stream:return hashlib.file_digest(stream,'sha256').hexdigest()

def write(path,value):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_text(value,encoding='utf-8',newline='\n')

def jsonfile(path,value):write(path,json.dumps(value,ensure_ascii=False,indent=2)+'\n')

def copy(source,dest):
    dest.parent.mkdir(parents=True,exist_ok=True);shutil.copy2(source,dest)

def guard():
    if not all(re.fullmatch(r'\d+\.\d+\.\d+',v) for v in [VERSION,*RELEASE['components'].values()]):raise ValueError('Three-part versions required')
    if VERSION=='1.1.0' or OUT.exists() or HISTORY.exists():raise ValueError('Refusing to overwrite a retained delivery')
    if VERSION not in (ROOT/'CHANGELOG.md').read_text(encoding='utf-8'):raise ValueError('Changelog entry required')
    for record in (ROOT/'release/history').glob('*.json'):
        legacy=json.loads(record.read_text(encoding='utf-8'))
        for item in legacy['files']:
            if digest(ROOT/legacy['sourceDirectory']/item['name'])!=item['sha256']:raise ValueError('Retained artifact changed: '+item['name'])

def inventory(stage,projects):
    packages={}
    for project in projects:
        assets=json.loads((ROOT/'src'/project/'obj/project.assets.json').read_text(encoding='utf-8'))
        nuget=Path(next(iter(assets['packageFolders'])))
        for identity,value in assets['libraries'].items():
            if value['type']=='package':packages[identity]=nuget/value['path']
    # Self-contained runtimes can live outside the project library entries.
    for config in (stage/'app').rglob('DBMonitor.*.runtimeconfig.json'):
        for framework in json.loads(config.read_text())['runtimeOptions'].get('includedFrameworks',[]):
            name=framework['name']+'.Runtime.'+('win-x64' if stage.name=='agent' else 'linux-x64')
            packages[name+'/'+framework['version']]=nuget/name.lower()/framework['version']
    components=[]
    for identity,folder in sorted(packages.items()):
        name,version=identity.split('/')
        if not folder.is_dir():raise ValueError('Missing dependency '+identity)
        nuspec=next(folder.glob('*.nuspec'))
        info={x.tag.split('}')[-1]:x for x in ET.parse(nuspec).getroot().find('./{*}metadata')}
        license=info.get('license');url=info.get('licenseUrl');files=[]
        for file in folder.rglob('*'):
            if file.is_file() and any(x in file.name.lower() for x in ('license','notice','copying','copyright')) and file.suffix.lower() in ('.txt','.md','.html','.htm',''):
                relative=Path('licenses')/(name+'-'+version)/file.relative_to(folder)
                copy(file,stage/relative);files.append(relative.as_posix())
        copy(nuspec,stage/'licenses'/(name+'-'+version)/nuspec.name)
        components.append(dict(name=name,version=version,purl='pkg:nuget/'+name+'@'+version,
                               license=None if license is None else dict(type=license.attrib.get('type'),value=license.text),
                               licenseUrl=None if url is None else url.text,noticeFiles=files))
    jsonfile(stage/'DEPENDENCIES.json',dict(product='DB Monitor',version=VERSION,components=components))
    write(stage/'licenses/README.txt','Third-party licenses remain applicable. DEPENDENCIES.json records resolved package and bundled runtime versions.\n')

def manifest(stage):
    jsonfile(stage/'SHA256SUMS.json',dict(version=VERSION,files={p.relative_to(stage).as_posix():digest(p) for p in sorted(stage.rglob('*')) if p.is_file() and p.name!='SHA256SUMS.json'}))

def reuse_deliveries(components=None):
    provenance={}
    for component,part,relative in [('portal','server','app/portal'),('receiver','server','app/receiver'),('windowsAgent','agent','app')]:
        if components is not None and component not in components:continue
        version=RELEASE['components'][component]
        history=json.loads((ROOT/'release/history'/(version+'.json')).read_text(encoding='utf-8'))
        kind='Agent' if component=='windowsAgent' else 'Portal' if history.get('kind')=='portal-only-patch' else 'Server'
        archive=next(x for x in history['files'] if x['name'].startswith('DBMonitor-'+kind+'-') and x['name'].endswith(('.zip','.tar.gz')))
        source=ROOT/history['sourceDirectory']/archive['name']
        if digest(source)!=archive['sha256']:raise ValueError('Source archive changed')
        extracted=STAGE/('source-'+kind.lower()+'-'+version)
        if not extracted.exists():
            extracted.mkdir()
            if source.suffix=='.zip':
                with zipfile.ZipFile(source) as z:
                    if any(Path(n).is_absolute() or '..' in Path(n).parts or ':' in n or '\\' in n for n in z.namelist()):raise ValueError('Unsafe ZIP path')
                    z.extractall(extracted)
                source_root=extracted
            else:
                with tarfile.open(source) as z:z.extractall(extracted,filter='data')
                source_root=next(extracted.iterdir())
            internal=json.loads((source_root/'SHA256SUMS.json').read_text(encoding='utf-8'))['files']
            for name,sha in internal.items():
                if Path(name).is_absolute() or '..' in Path(name).parts or digest(source_root/name)!=sha:raise ValueError('Invalid source member '+name)
        else:source_root=extracted if kind=='Agent' else next(extracted.iterdir())
        origin=source_root/('app' if component=='windowsAgent' else 'app/'+component)
        destination=STAGE/part/relative
        shutil.copytree(origin,destination)
        provenance[component]=dict(version=version,sourceArchive=source.relative_to(ROOT).as_posix(),sourceSha256=archive['sha256'],files={p.relative_to(origin).as_posix():digest(p) for p in sorted(origin.rglob('*')) if p.is_file()})
        if not (STAGE/part/'licenses').exists():
            shutil.copytree(source_root/'licenses',STAGE/part/'licenses')
            dependencies=json.loads((source_root/'DEPENDENCIES.json').read_text(encoding='utf-8'));dependencies['version']=VERSION
            jsonfile(STAGE/part/'DEPENDENCIES.json',dependencies)
    jsonfile(STAGE/'BINARY-PROVENANCE.json',provenance)
    RELEASE.update(kind='full-delivery',reusedComponents={k:v['version'] for k,v in provenance.items()},
                   upgradeOrder=['server components that are older than manifest','windowsAgent only if older than '+RELEASE['components']['windowsAgent']])

def stage(dotnet,reuse=False,reuse_components=None):
    if STAGE.exists():raise ValueError('Staging exists; inspect it rather than overwrite it')
    STAGE.mkdir(parents=True)
    if reuse:reuse_deliveries()
    else:
        if reuse_components:reuse_deliveries(set(reuse_components))
        for component,rid,output in [('Agent','win-x64','agent/app'),('Receiver','linux-x64','server/app/receiver'),('Portal','linux-x64','server/app/portal')]:
            if ('windowsAgent' if component=='Agent' else component.lower()) in (reuse_components or []):continue
            subprocess.run([str(dotnet),'publish',str(ROOT/f'src/DBMonitor.{component}'),'-c','Release','-r',rid,'--self-contained','true','-o',str(STAGE/output),'--nologo'],check=True,cwd=ROOT)
    for part in ('agent','server'):
        path=STAGE/part
        for file in (path/'app').rglob('*.pdb'):file.unlink()
        for file in (TEMPLATE/part).iterdir():
            if file.is_file():
                if file.suffix=='.ps1':(path/file.name).write_text(file.read_text(encoding='utf-8-sig'),encoding='utf-8-sig')
                else:copy(file,path/file.name)
        jsonfile(path/'RELEASE.json',RELEASE);copy(ROOT/'NOTICE.txt',path/'NOTICE.txt')
        if not reuse:inventory(path,['DBMonitor.Agent'] if part=='agent' else ['DBMonitor.Portal','DBMonitor.Receiver'])
        else:copy(STAGE/'BINARY-PROVENANCE.json',path/'BINARY-PROVENANCE.json')
        if reuse_components:copy(STAGE/'BINARY-PROVENANCE.json',path/'BINARY-PROVENANCE.json')
    agent=STAGE/'agent'
    script=(ROOT/'scripts/Install-WindowsAgent.ps1').read_text(encoding='utf-8-sig')
    marker='if ($GmsaAccount) {'
    if marker not in script:raise ValueError('Installer hook changed')
    check="""if (-not [Environment]::Is64BitOperatingSystem -or -not [Environment]::Is64BitProcess) { throw 'Use 64-bit Windows PowerShell for this x64 package.' }
$release=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'RELEASE.json') -Raw -Encoding UTF8|ConvertFrom-Json
$packageVersion=& (Join-Path $source 'DBMonitor.Agent.exe') --version
if ($LASTEXITCODE -ne 0 -or $packageVersion.Trim() -ne $release.components.windowsAgent) { throw 'Agent version differs from package manifest.' }
"""
    (agent/'Install-WindowsAgent.ps1').write_text(script.replace(marker,check+marker,1),encoding='utf-8-sig')
    copy(ROOT/'scripts/Grant-MonitoringAccess.sql',agent/'Grant-MonitoringAccess.sql')
    for part in ('agent','server'):
        write(STAGE/part/'README.md',f'# DB Monitor v{VERSION}\n\n四川长虹佳华信息产品有限责任公司\n\n请阅读 docs/{GUIDE_NAME}，该手册包含完整首次安装、升级、回退和卸载步骤。\n\n实际组件：Portal {RELEASE["components"]["portal"]}，Receiver {RELEASE["components"]["receiver"]}，Windows Agent {RELEASE["components"]["windowsAgent"]}。发行号与程序版本分别管理；组件已达到对应版本时无需重装。\n\n先升级旧 Server，再逐节点升级旧 Agent；首次安装、卸载不能代替升级。手册中的已知问题仍然适用。\n')
    print('Staged '+str(STAGE),flush=True)

def zipdir(stage,output):
    with zipfile.ZipFile(output,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as archive:
        for file in sorted(stage.rglob('*')):
            if file.is_file():archive.write(file,file.relative_to(stage).as_posix())

def pack():
    RELEASE.update(json.loads((STAGE/'server/RELEASE.json').read_text(encoding='utf-8')))
    candidate=STAGE/'candidate'
    if candidate.exists():raise ValueError('Candidates already exist; verify them first')
    candidate.mkdir()
    documents=STAGE/'documents';documents.mkdir()
    copy(GUIDE,documents/GUIDE_NAME)
    copy(ROOT/f'release/validation-{VERSION}.md',documents/'验证记录.md')
    for file in (STAGE/'authored-documents').iterdir():
        if file.is_file() and file.suffix in ('.md','.docx','.pdf'):copy(file,documents/file.name)
    jsonfile(documents/'RELEASE.json',RELEASE)
    for part in ('agent','server'):shutil.copytree(documents,STAGE/part/'docs')
    agent=STAGE/'agent';server=STAGE/'server'
    manifest(agent);agentZip=candidate/f'DBMonitor-Agent-v{VERSION}-win-x64.zip';zipdir(agent,agentZip)
    copy(agentZip,server/'distributions/windows-agent.zip')
    copy(documents/'Agent接入速查.md',server/'distributions/onboarding.md')
    manifest(server)
    output=candidate/f'DBMonitor-Server-v{VERSION}-linux-x64.tar.gz'
    def normalize(info):
        info.uid=info.gid=0;info.uname=info.gname='root'
        info.mode=0o755 if info.isdir() or info.name.endswith(('/install.sh','/uninstall.sh','/DBMonitor.Portal','/DBMonitor.Receiver')) else 0o644
        return info
    with tarfile.open(output,'w:gz',compresslevel=6) as archive:archive.add(server,arcname=output.name[:-7],filter=normalize)
    zipdir(documents,candidate/f'DBMonitor-v{VERSION}-Documents.zip')
    copy(documents/GUIDE_NAME,candidate/GUIDE_NAME)
    for suffix in ('.docx','.pdf'):copy(documents/('安装部署与升级手册'+suffix),candidate/('安装部署与升级手册'+suffix))
    for name in ('使用手册.md','使用手册.docx','使用手册.pdf','交付说明.md'):
        if (documents/name).exists():copy(documents/name,candidate/name)
    copy(documents/'验证记录.md',candidate/'验证记录.md')
    jsonfile(candidate/'RELEASE.json',RELEASE)
    write(candidate/'SHA256SUMS.txt',''.join(digest(p)+'  '+p.name+'\n' for p in sorted(candidate.iterdir()) if p.is_file()))
    print('Packed candidates '+str(candidate),flush=True)

def verify():
    RELEASE.update(json.loads((STAGE/'server/RELEASE.json').read_text(encoding='utf-8')))
    candidate=STAGE/'candidate'
    for line in (candidate/'SHA256SUMS.txt').read_text(encoding='utf-8').splitlines():
        expected,name=line.split('  ',1)
        if digest(candidate/name)!=expected:raise ValueError('Candidate hash mismatch '+name)
    for part in ('agent','server'):
        path=STAGE/part
        if json.loads((path/'RELEASE.json').read_text(encoding='utf-8'))!=RELEASE:raise ValueError('Release mismatch')
        hashes=json.loads((path/'SHA256SUMS.json').read_text(encoding='utf-8'))['files']
        for name,expected in hashes.items():
            if digest(path/name)!=expected:raise ValueError('Staged hash mismatch '+name)
            if any(x in name.lower().split('/') for x in ('server.txt','.local','issuer','secrets')) or name.lower().endswith(('.pfx','.key','.pem','.token','.code','.db')):raise ValueError('Unexpected private file '+name)
        for component in (['Agent'] if part=='agent' else ['Portal','Receiver']):
            app=path/'app' if part=='agent' else path/'app'/component.lower()
            deps=json.loads((app/f'DBMonitor.{component}.deps.json').read_text())
            version=RELEASE['components']['windowsAgent' if component=='Agent' else component.lower()]
            if f'DBMonitor.{component}/{version}' not in deps['libraries']:raise ValueError('Binary version mismatch')
        if part=='agent':
            with zipfile.ZipFile(candidate/f'DBMonitor-Agent-v{VERSION}-win-x64.zip') as archive:
                if set(archive.namelist())!=set(hashes)|{'SHA256SUMS.json'}:raise ValueError('ZIP membership mismatch')
                for name,expected in hashes.items():
                    if hashlib.sha256(archive.read(name)).hexdigest()!=expected:raise ValueError('ZIP content mismatch')
        else:
            with tarfile.open(candidate/f'DBMonitor-Server-v{VERSION}-linux-x64.tar.gz') as archive:
                files={}
                # Read in archive order so compressed members are never repeatedly decompressed.
                for member in archive:
                    if not member.isfile():continue
                    name=member.name.split('/',1)[1];files[name]=member
                    if name in hashes and hashlib.file_digest(archive.extractfile(member),'sha256').hexdigest()!=hashes[name]:raise ValueError('TAR content mismatch')
                if set(files)!=set(hashes)|{'SHA256SUMS.json'}:raise ValueError('TAR membership mismatch')
                for component in ('Portal','Receiver'):
                    if files[f'app/{component.lower()}/DBMonitor.{component}'].mode!=0o755:raise ValueError('Linux executable mode invalid')
    result=subprocess.run([str(STAGE/'agent/app/DBMonitor.Agent.exe'),'--version'],capture_output=True,text=True,check=True)
    if result.stdout.strip()!=RELEASE['components']['windowsAgent']:raise ValueError('Actual Agent version mismatch')
    print('Verified archive contents, manifests, binary versions, Windows executable and Linux modes.',flush=True)

def finalize():
    verify();shutil.copytree(STAGE/'candidate',OUT)
    jsonfile(HISTORY,dict(schemaVersion=1,**RELEASE,sourceDirectory=OUT.relative_to(ROOT).as_posix(),
                        validation=f'release/validation-{VERSION}.md',
                        files=[dict(name=p.name,bytes=p.stat().st_size,sha256=digest(p)) for p in sorted(OUT.iterdir()) if p.is_file()]))
    print('Frozen '+str(OUT),flush=True)

if __name__=='__main__':
    parser=argparse.ArgumentParser();parser.add_argument('action',choices=['stage','pack','verify','finalize']);parser.add_argument('--dotnet',type=Path,default=ROOT/'.local/dotnet-sdk/dotnet.exe');parser.add_argument('--reuse-deliveries',action='store_true');parser.add_argument('--reuse-components',nargs='+',choices=['portal','receiver','windowsAgent']);args=parser.parse_args()
    if args.reuse_deliveries and args.reuse_components:parser.error('Choose full or partial reuse, not both')
    guard()
    if args.action=='stage':stage(args.dotnet,args.reuse_deliveries,args.reuse_components)
    else:globals()[args.action]()
