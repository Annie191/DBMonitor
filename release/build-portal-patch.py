"""Build an immutable Portal-only patch on the retained full release."""
from pathlib import Path
import argparse,hashlib,json,re,shutil,tarfile,xml.etree.ElementTree as ET

ROOT=Path(__file__).resolve().parents[1]
props={x.tag:x.text for x in ET.parse(ROOT/'release/Version.props').getroot().find('PropertyGroup')}
parser=argparse.ArgumentParser()
parser.add_argument('--base-release',default='1.1.1')
parser.add_argument('--validation-file',required=True,help='Completed validation record, relative to repository root')
args=parser.parse_args()
version=props['DBMonitorReleaseVersion'];assert re.fullmatch(r'\d+\.\d+\.\d+',version)
assert props['DBMonitorPortalVersion']==version
validation=ROOT/args.validation_file
assert validation.is_file() and validation.resolve().is_relative_to(ROOT.resolve())
out=ROOT/'artifacts'/('DBMonitor-v'+version);history=ROOT/'release/history'/(version+'.json')
assert not out.exists() and not history.exists(),'Existing release must not be replaced'
stage=ROOT/'.local/release-staging'/version/'patch';stage.mkdir()
def digest(path):
 with path.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def write(path,value):path.write_text(json.dumps(value,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
baseline=json.loads((ROOT/'release/history'/(args.base_release+'.json')).read_text(encoding='utf-8'))
assert all(digest(ROOT/baseline['sourceDirectory']/x['name'])==x['sha256'] for x in baseline['files'])
app=stage/'app/portal';shutil.copytree(ROOT/'.local/release-staging'/version/'portal/app',app)
for p in app.rglob('*.pdb'):p.unlink()
old=ROOT/'.local/release-staging'/args.base_release/'server'
shutil.copytree(old/'licenses',stage/'licenses')
deps=json.loads((old/'DEPENDENCIES.json').read_text(encoding='utf-8'));deps['version']=version;write(stage/'DEPENDENCIES.json',deps)
shutil.copy2(ROOT/'NOTICE.txt',stage/'NOTICE.txt')
shutil.copy2(ROOT/f'docs/portal-patch-{version}.md',stage/'README.md')
shutil.copy2(validation,stage/'VALIDATION.md')
release=dict(product='DB Monitor',version=version,releaseDate=props['DBMonitorReleaseDate'],kind='portal-only-patch',baseRelease=args.base_release,components=dict(portal=props['DBMonitorPortalVersion'],receiver=props['DBMonitorReceiverVersion'],windowsAgent=props['DBMonitorAgentVersion']),upgradeComponents=['portal'],dataMigration=False,productionDeployment='not performed')
if props.get('DBMonitorReleaseNotesFile'):
 notes=json.loads((ROOT/props['DBMonitorReleaseNotesFile']).read_text(encoding='utf-8'))
 assert notes['version']==version
 release.update({k:notes[k] for k in ('knownIssues','resolvedIssues','dataMigration','migrationNotes','rollbackNotes','providerValidation') if k in notes})
write(stage/'RELEASE.json',release)
assert release['components']['receiver']==baseline['components']['receiver']
assert release['components']['windowsAgent']==baseline['components']['windowsAgent']
assert 'DBMonitor.Portal/'+version in json.loads((app/'DBMonitor.Portal.deps.json').read_text())['libraries']
manifest={p.relative_to(stage).as_posix():digest(p) for p in sorted(stage.rglob('*')) if p.is_file()}
write(stage/'SHA256SUMS.json',dict(version=version,files=manifest))
candidate=ROOT/'.local/release-staging'/version/'candidate';candidate.mkdir()
archive=candidate/f'DBMonitor-Portal-v{version}-linux-x64.tar.gz'
def normalize(info):
 info.uid=info.gid=0;info.uname=info.gname='root';info.mode=0o755 if info.isdir() or info.name.endswith('/DBMonitor.Portal') else 0o644;return info
with tarfile.open(archive,'w:gz',compresslevel=6) as tar:tar.add(stage,arcname=archive.name[:-7],filter=normalize)
with tarfile.open(archive) as tar:
 seen=set()
 for m in tar:
  if not m.isfile():continue
  name=m.name.split('/',1)[1];seen.add(name)
  if name=='app/portal/DBMonitor.Portal':assert m.mode==0o755
  if name in manifest:assert hashlib.file_digest(tar.extractfile(m),'sha256').hexdigest()==manifest[name]
 assert seen==set(manifest)|{'SHA256SUMS.json'}
shutil.copy2(stage/'README.md',candidate/'Portal补丁升级说明.md');shutil.copy2(stage/'RELEASE.json',candidate/'RELEASE.json')
(candidate/'SHA256SUMS.txt').write_text(''.join(digest(p)+'  '+p.name+'\n' for p in sorted(candidate.iterdir()) if p.is_file()),encoding='utf-8')
shutil.copytree(candidate,out)
write(history,dict(schemaVersion=1,**release,sourceDirectory=out.relative_to(ROOT).as_posix(),validation=dict(record=validation.relative_to(ROOT).as_posix(),sha256=digest(validation)),files=[dict(name=p.name,bytes=p.stat().st_size,sha256=digest(p)) for p in sorted(out.iterdir()) if p.is_file()]))
print('Frozen Portal-only patch '+str(out))
