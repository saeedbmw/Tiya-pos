from pathlib import Path
import xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
checks={}
for rel in ['src/TiyaPos.ManagerPwa/index.html','src/TiyaPos.ManagerApi/wwwroot/index.html']:
 s=(root/rel).read_text(encoding='utf-8')
 checks[f'{rel}: no Wake UI']=all(x not in s for x in ['wakeComputer','wolTargetId','wakeMessage','روشن‌کردن کامپیوتر خاموش'])
 checks[f'{rel}: shutdown/restart preserved']='powerShutdown' in s and 'powerRestart' in s and 'powerCancel' in s
for rel in ['src/TiyaPos.ManagerPwa/app.js','src/TiyaPos.ManagerApi/wwwroot/app.js']:
 s=(root/rel).read_text(encoding='utf-8')
 checks[f'{rel}: no Wake handler']='wakeComputer' not in s and 'wake.request' not in s
 checks[f'{rel}: manager live-view ticket preserved']='/api/manager/relay/ticket' in s
 checks[f'{rel}: remote view preserved']="$('relayConnect').addEventListener" in s and 'relayConnect' in s
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks['Central auth no longer issues Wake ticket']='central_passkey.authentication_verified' in relay and 'central_passkey.wake_ticket_issued' not in relay
checks['Central identity advertises power-on disabled']='remotePowerOn = false' in relay
checks['Wake Gateway websocket is hard-disabled']='StatusCodes.Status404NotFound' in relay[relay.index('app.Map("/ws/wake/{agentId}"'):relay.index('app.Map("/ws/manager/{agentId}"')]
checks['Wake manager websocket is hard-disabled']='StatusCodes.Status404NotFound' in relay[relay.index('app.Map("/ws/wake-manager/{agentId}"'):relay.index('app.Map("/ws/manager/{agentId}"')]
checks['Stage 46 roadmap removes planned WOL']='(حذف‌شده در مرحله ۴۶)' in (root/'docs/ROADMAP_FA.md').read_text(encoding='utf-8')
checks['Stage 46 migration instructions exist']='Wake Gateway' in (root/'docs/STAGE46_REMOTE_POWER_ON_REMOVAL_FA.md').read_text(encoding='utf-8')
for p in root.rglob('*.csproj'): ET.parse(p)
checks['All csproj XML parse']=True
for p in root.rglob('*.json'):
 import json
 json.loads(p.read_text(encoding='utf-8'))
checks['All JSON parse']=True
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' - '+k)
failed=[k for k,v in checks.items() if not v]
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
