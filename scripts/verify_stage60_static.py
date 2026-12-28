#!/usr/bin/env python3
"""Stage60 WIP3 static checks; does not compile or execute C#."""
import argparse, hashlib, json, posixpath, sys, zipfile, xml.etree.ElementTree as ET
from pathlib import Path
p=argparse.ArgumentParser();p.add_argument('archive');a=p.parse_args()
checks=[]
def check(label,ok,detail=''):
 checks.append(bool(ok)); print(f"{'PASS' if ok else 'FAIL'} | {label} | {detail}")
root='work/src/stage48_work/tiya_29_work/'
projects={'TiyaPos.Desktop':('net10.0-windows','UseWPF'),'TiyaPos.ManagerApi':('net10.0',None),'TiyaPos.RelayServer':('net10.0',None),'TiyaPos.RelayAgent':('net10.0-windows','UseWindowsForms'),'TiyaPos.SecureGateway':('net10.0',None)}
try:
 with zipfile.ZipFile(a.archive) as z:
  names=z.namelist(); files=set(names)
  check('ZIP CRC',z.testzip() is None)
  check('No duplicate archive entries',len(names)==len(files))
  check('Safe relative archive paths',all(not n.startswith(('/', '\\')) and '..' not in n.replace('\\','/').split('/') for n in names))
  parsed={}
  for n in names:
   if n.lower().endswith(('.xaml','.csproj','.json')):
    try:
     raw=z.read(n); parsed[n]=json.loads(raw.decode('utf-8-sig')) if n.lower().endswith('.json') else ET.fromstring(raw)
    except Exception as e: check('Parse '+n,False,str(e))
  check('XML/JSON parse',len(parsed)==sum(n.lower().endswith(('.xaml','.csproj','.json')) for n in names),str(len(parsed)))
  for project,(tf,flag) in projects.items():
   n=root+'src/'+project+'/'+project+'.csproj'; x=parsed.get(n)
   check(project+' exists',x is not None)
   if x is None: continue
   check(project+' target',x.findtext('./PropertyGroup/TargetFramework')==tf,tf)
   if flag: check(project+' '+flag,x.findtext('./PropertyGroup/'+flag)=='true')
   for ref in x.findall('.//ProjectReference')+x.findall('.//Content'):
    target=ref.get('Include','').replace('\\','/')
    if '$(' in target or '*' in target: continue
    path=posixpath.normpath(posixpath.join(posixpath.dirname(n),target))
    check(project+' referenced file',path in files,path)
  xamls=[n for n in names if n.endswith('.xaml')]
  for n in xamls:
   code=n+'.cs'; check('XAML code-behind',code in files,code)
  check('WIP1/WIP2 scripts present',all(root+'scripts/'+n in files for n in ('verify_stage60_build.ps1','verify_stage60_dependencies.ps1')))
except (OSError,zipfile.BadZipFile) as e:
 check('Archive open',False,str(e))
print(f'SUMMARY {sum(checks)}/{len(checks)} passed')
print('SCOPE: static only; no C# compilation, WPF runtime or SQLite integration.')
sys.exit(0 if all(checks) else 1)
