#!/usr/bin/env python3
"""Consistent offline backup. Stop both units, archive data/config/apps, restart in finally."""
import argparse
import datetime as dt
import json
import os
from pathlib import Path
import subprocess
import tarfile

def run(*args):return subprocess.run(args,check=True,capture_output=True,text=True)

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--installation',type=Path,default=Path('/etc/dbmonitor/installation.json'))
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    if os.getuid()!=0:raise ValueError('Run as root')
    os.umask(0o077)
    if not args.output.is_absolute() or args.output.exists() or not args.output.parent.is_dir():raise ValueError('Choose a new absolute output filename in an existing directory')
    info=json.loads(args.installation.read_text())
    roots={label:Path(info[key]) for label,key in [('app','appDirectory'),('config','configDirectory'),('data','dataDirectory')]}
    for path in roots.values():
        if not path.is_absolute() or path.resolve()!=path or len(path.parts)<3 or not path.is_dir():raise ValueError('Invalid installation directory')
        if path in args.output.parents:raise ValueError('Backup destination must be outside the installation')
    units=info['units']
    if units!=[info['servicePrefix']+'-portal.service',info['servicePrefix']+'-receiver.service']:raise ValueError('Unexpected service names')
    active=[unit for unit in units if subprocess.run(['systemctl','is-active','--quiet',unit]).returncode==0]
    temp=args.output.with_name(args.output.name+'.incomplete')
    if temp.exists():raise ValueError('Incomplete backup already exists; inspect it first')
    try:
        run('systemctl','stop',*units)
        with tarfile.open(temp,'w:gz') as archive:
            for name,path in roots.items():archive.add(path,arcname=name,recursive=True)
            for unit in units:archive.add('/etc/systemd/system/'+unit,arcname='systemd/'+unit)
        temp.chmod(0o600);temp.rename(args.output)
        print(json.dumps({'backup':str(args.output),'bytes':args.output.stat().st_size,'createdAtUtc':dt.datetime.now(dt.timezone.utc).isoformat()}))
    finally:
        if active:run('systemctl','start',*active)

if __name__=='__main__':main()
