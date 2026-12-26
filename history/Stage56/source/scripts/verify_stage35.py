from pathlib import Path
import re, json, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
agent=(root/'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
remote=(root/'src/TiyaPos.RelayAgent/Services/RemoteInputService.cs').read_text(encoding='utf-8')
power=(root/'src/TiyaPos.RelayAgent/Services/PowerManagementService.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
doc=(root/'docs/STAGE35_REMOTE_CONTROL_FA.md').read_text(encoding='utf-8')
checks={
 'broker loads separate per-agent control secrets':'TIYA_RELAY_CONTROL_SECRETS' in relay and 'LoadAgentSecrets' in relay,
 'broker loads separate per-agent power secrets':'TIYA_RELAY_POWER_SECRETS' in relay,
 'broker signs HMAC control grants':'start|{agentId}|{session}|{expiry}' in relay and 'HMACSHA256.HashData' in relay,
 'broker signs command envelope matching agent canonical':'cmd|{agentId}|{session}|{sequence}|{at}|{action}|{x:R}|{y:R}|{value}|{key ?? ""}' in relay,
 'broker restricts control actions':'mouse.move' in relay and 'key.release_all' in relay,
 'broker signs only shutdown/restart with delay bound':'shutdown' in relay and 'delay is < 60 or > 900' in relay,
 'agent rejects overlapping active control sessions':'IsActive) return false' in remote,
 'agent stop preserves indicator while view remains':'if (!isViewing) ScreenViewIndicator.Hide()' in agent,
 'broker stops control on manager disconnect':'control.session.auto_stopped' in relay,
 'PWA starts and stops control session':'control.session.start' in js and 'control.session.stop' in js,
 'PWA sends normalized pointer coordinates':'normalizedPoint(event)' in js and 'mouse.move' in js,
 'PWA supports limited keyboard keys':'remote-keypad' in html and 'key.press' in js,
 'PWA asks confirmation before power command':'confirm(action===' in js,
 'PWA exposes power cancel':'power.cancel' in js and 'powerCancel' in html,
 'browser contains no control/power HMAC secret':'TIYA_REMOTE_CONTROL_SECRET' not in js and 'TIYA_REMOTE_POWER_SECRET' not in js,
 'PWA cache version incremented':'tiya-manager-pwa-v14' in (root/'src/TiyaPos.ManagerPwa/sw.js').read_text(),
 'served assets synchronized':all((root/'src/TiyaPos.ManagerPwa'/n).read_bytes()==(root/'src/TiyaPos.ManagerApi/wwwroot'/n).read_bytes() for n in ['app.js','index.html','styles.css','sw.js','manifest.webmanifest']),
 'stage documentation present':doc and 'WSS/TLS' in doc,
}
for name,ok in checks.items(): print(('PASS ' if ok else 'FAIL ')+name)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
if not all(checks.values()): raise SystemExit(1)
for p in root.rglob('*.csproj'): ET.parse(p)
for p in root.rglob('*.xaml'): ET.parse(p)
for p in root.rglob('*.json'): json.loads(p.read_text(encoding='utf-8'))
for p in root.rglob('*.webmanifest'): json.loads(p.read_text(encoding='utf-8'))
print('PASS XML/JSON validation')
