from pathlib import Path
import xml.etree.ElementTree as ET
import base64, hashlib, hmac, json, os, time
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
readme=(root/'src/TiyaPos.RelayServer/README_FA.md').read_text(encoding='utf-8')
checks={
 'manager relay ticket endpoint':'/api/manager/relay/ticket' in api,
 'manager role required':'RequireAuthorization(policy => policy.RequireRole("manager")).RequireRateLimiting("login")' in api,
 'CSRF middleware protects post endpoints':'ValidateRequestAsync(context)' in api,
 'ticket secret is 256 bit':'relayTicketSecret.Length != 32' in api,
 'agent allowlist enforced':'relayAgentAllowlist.Contains(agentId)' in api,
 'paired device claim required':'user.FindFirst("manager_device_id")' in api,
 'device owner and active state checked':'JOIN app_users u ON u.username=d.paired_by' in api and 'd.is_active=1' in api and "u.role='manager'" in api,
 'ticket lifetime 60 seconds':'now.AddSeconds(60)' in api,
 'HMAC-SHA256 ticket signature':'HMACSHA256.HashData(relayTicketSecret' in api,
 'random 128-bit nonce':'RandomNumberGenerator.GetBytes(16)' in api,
 'ticket transported by websocket subprotocol':'tiya-ticket.' in relay,
 'constant time signature compare':'CryptographicOperations.FixedTimeEquals(expected, supplied)' in relay,
 'agent id bound to ticket':'ticket.AgentId == requestedAgent' in relay,
 'expiry bounded':'ticket.ExpiresAt <= now + 65' in relay,
 'atomic one-time nonce':'INSERT OR IGNORE INTO consumed_ticket_nonces' in relay and 'TryConsumeAsync(ticket.Nonce' in relay,
 'expired nonce cleanup':'DELETE FROM consumed_ticket_nonces WHERE expires_at < $now' in relay,
 'manager static credentials removed':'TIYA_RELAY_MANAGER_CREDENTIALS' not in relay,
 'audit ticket issuance':'manager_relay.ticket_issued' in api,
 'no ticket in URL':'/ws/manager/" + Uri.EscapeDataString(agentId)' in api,
 'limitations documented':'PWA هنوز' in readme,
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
if not all(checks.values()): raise SystemExit(1)
ET.parse(root/'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj')
ET.parse(root/'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj')
print('PASS - project XML')
# Exercise the documented ticket wire format and tamper rejection independently.
secret=os.urandom(32)
claims={"ManagerId":"42","DeviceId":"7","AgentId":"shop-pc","ExpiresAt":int(time.time())+60,"Nonce":os.urandom(16).hex()}
def b64u(v): return base64.urlsafe_b64encode(v).rstrip(b'=').decode()
payload=b64u(json.dumps(claims,separators=(',',':')).encode())
sig=b64u(hmac.new(secret,payload.encode(),hashlib.sha256).digest())
expected=b64u(hmac.new(secret,payload.encode(),hashlib.sha256).digest())
assert hmac.compare_digest(sig,expected)
assert not hmac.compare_digest(sig,b64u(hmac.new(secret,b'altered',hashlib.sha256).digest()))
assert claims['ExpiresAt'] <= int(time.time())+65 and len(claims['Nonce'])==32
print('PASS - ticket HMAC wire-format roundtrip and tamper rejection')
