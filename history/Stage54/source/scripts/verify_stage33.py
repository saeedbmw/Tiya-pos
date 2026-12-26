from pathlib import Path
import re, json, sys
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
pwa=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
sw=(root/'src/TiyaPos.ManagerPwa/sw.js').read_text(encoding='utf-8')
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks={
 'ticket endpoint requires manager role':'/api/manager/relay/ticket' in api and 'RequireRole("manager")' in api[api.index('/api/manager/relay/ticket'):api.index('/api/manager/summary')],
 'paired device claim is required':'manager_device_id' in api[api.index('/api/manager/relay/ticket'):api.index('/api/manager/summary')],
 'manager identity resolved through active paired device':'JOIN app_users u ON u.username=d.paired_by' in api,
 'agent allowlist enforced':'relayAgentAllowlist.Contains(agentId)' in api,
 'ticket sent in websocket subprotocol':'tiya-ticket.' in pwa and 'new WebSocket(issued.websocketUrl' in pwa,
 'ticket not added to URL':'websocketUrl+' not in pwa and 'searchParams.set' not in pwa,
 'live-view panel exists':'id="relayScreen"' in html and 'id="relayAgentId"' in html,
 'screen view starts after socket open':"relaySend('screen.view.start')" in pwa,
 'capture polling is bounded':"setInterval(()=>relaySend('screen.capture.request'),1500)" in pwa,
 'jpeg and base64 validation exists':"msg.mime!=='image/jpeg'" in pwa and '2_100_000' in pwa,
 'disconnect clears capture timer':'relayStopCapture()' in pwa and "'screen.view.stop'" in pwa,
 'service worker cache bumped':'tiya-manager-pwa-v14' in sw,
 'unexpected manager disconnect stops capture':'screen.view.auto_stopped' in relay and 'last_manager_disconnected' in relay,
 'documentation exists':(root/'docs/STAGE33_PWA_RELAY_LIVE_VIEW_FA.md').exists(),
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
print(f'{sum(checks.values())}/{len(checks)} passed')
sys.exit(0 if all(checks.values()) else 1)
