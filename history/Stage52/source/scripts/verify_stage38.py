from pathlib import Path
import xml.etree.ElementTree as ET
ROOT=Path(__file__).resolve().parents[1]
relay=(ROOT/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
wake=(ROOT/'src/TiyaPos.WakeGateway/Program.cs').read_text(encoding='utf-8')
pwa=(ROOT/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(ROOT/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
sw=(ROOT/'src/TiyaPos.ManagerPwa/sw.js').read_text(encoding='utf-8')
checks={
 'relay_wake_gateway_route':'/ws/wake/{agentId}' in relay,
 'relay_manager_wake_route':'/ws/wake-manager/{agentId}' in relay,
 'wake_gateway_credential_separation':'TIYA_RELAY_WAKE_CREDENTIALS' in relay and 'WakeCredentials.Load()' in relay,
 'wake_gateway_bearer_auth':'Bearer(ctx, out var token)' in relay,
 'wake_gateway_hello_validation':'wake.hello' in relay and 'tiya-relay.v1' in relay,
 'wake_command_allowlist':'wake.execute' in wake and 'targets.ContainsKey(targetId)' in wake,
 'wake_response_correlation':'requestId' in relay and 'CompleteAsync' in relay,
 'pending_request_expiry':'ExpiresAt' in relay and 'now + 45' in relay,
 'pending_queue_bound':'_pending.Count >= 10000' in relay,
 'relay_wake_rate_limit':'now - prior < 60' in relay,
 'gateway_outbound_websocket':'ClientWebSocket' in wake and 'ConnectAsync(settings.Url' in wake,
 'wss_required_except_localhost':'must use WSS' in wake,
 'relay_endpoint_bound_to_agent_id':'exactly /ws/wake/{agentId}' in wake,
 'gateway_reconnect_backoff':'Math.Min(60, delay * 2)' in wake,
 'gateway_heartbeat':'wake.heartbeat' in wake and 'TimeSpan.FromSeconds(20)' in wake,
 'serialized_outbound_sequence':'class RelaySender' in wake and 'createMessage(++_sequence)' in wake,
 'gateway_local_target_allowlist':'ParseTargets' in wake and 'TARGET_NOT_ALLOWED' in wake,
 'magic_packet_still_102_bytes':'new byte[102]' in wake and 'i < 16' in wake,
 'local_cooldown':'now - prev < 60' in wake,
 'pwa_wake_ticket_flow':'/api/manager/relay/ticket' in pwa and '/ws/wake-manager/' in pwa,
 'pwa_explicit_nonconfirmation':'روشن‌شدن کامپیوتر هنوز تأیید نشده' in pwa,
 'pwa_wake_button':'id="wakeComputer"' in html and "$('wakeComputer').addEventListener" in pwa,
 'service_worker_cache_bumped':'tiya-manager-pwa-v11' in sw,
 'audit_trail':'wake_gateway.connected' in relay and 'wol.relay_result' in wake,
 'docs_present':(ROOT/'docs/STAGE38_WAKE_RELAY_BRIDGE_FA.md').exists(),
 'offline_ticket_blocker_documented':'Manager API محلی' in (ROOT/'docs/STAGE38_WAKE_RELAY_BRIDGE_FA.md').read_text(encoding='utf-8'),
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
if not all(checks.values()): raise SystemExit(1)
ET.parse(ROOT/'src/TiyaPos.WakeGateway/TiyaPos.WakeGateway.csproj')
ET.parse(ROOT/'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj')
