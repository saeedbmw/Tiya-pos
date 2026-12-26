from pathlib import Path
import json, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
js=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
css=(root/'src/TiyaPos.ManagerPwa/styles.css').read_text(encoding='utf-8')
sw=(root/'src/TiyaPos.ManagerPwa/sw.js').read_text(encoding='utf-8')
agent=(root/'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
checks={
 'automatic reconnect uses bounded exponential backoff':'relayScheduleReconnect' in js and 'Math.min(30000,2000*Math.pow(2' in js,
 'manual disconnect disables reconnect':'relayWanted=false' in js,
 'reconnect requests a fresh relay ticket':'request(\'/api/manager/relay/ticket\'' in js,
 'heartbeat health polling every 15 seconds':'setInterval(beat,15000)' in js,
 'round-trip latency measured from health response':'performance.now()-started' in js and 'relayHealthRequests' in js,
 'computer and POS health states displayed':'relayPcHealth' in html and 'msg.status===\'online\'' in js,
 'last response timestamp displayed':'relayLastSeen' in html and 'relayLastSeenAt' in js,
 'browser online/offline transitions handled':"addEventListener('offline'" in js and "addEventListener('online'" in js,
 'telemetry layout responsive':'relay-telemetry' in css and 'grid-template-columns:repeat(2' in css,
 'PWA cache version incremented':'tiya-manager-pwa-v14' in sw,
 'local API failure does not terminate relay agent':'catch (HttpRequestException) { return \"unavailable\"; }' in agent,
 'local API timeout does not terminate relay agent':'catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)' in agent,
 'served assets synchronized':all((root/'src/TiyaPos.ManagerPwa'/n).read_bytes()==(root/'src/TiyaPos.ManagerApi/wwwroot'/n).read_bytes() for n in ['app.js','index.html','styles.css','sw.js','manifest.webmanifest']),
}
for name,ok in checks.items(): print(('PASS ' if ok else 'FAIL ')+name)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
if not all(checks.values()): raise SystemExit(1)
for p in root.rglob('*.csproj'): ET.parse(p)
for p in root.rglob('*.xaml'): ET.parse(p)
for p in root.rglob('*.json'): json.loads(p.read_text(encoding='utf-8'))
for p in root.rglob('*.webmanifest'): json.loads(p.read_text(encoding='utf-8'))
print('PASS XML/JSON validation')
