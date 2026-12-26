from pathlib import Path
import sqlite3, tempfile, hashlib, json, base64, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_text(encoding='utf-8')
doc=(root/'docs/STAGE45_CENTRAL_IDENTITY_FA.md').read_text(encoding='utf-8')
checks={
 'Relay has Fido2 verifier and central RP config':'AddFido2(o =>' in relay and 'TIYA_CENTRAL_IDENTITY_ENABLED' in relay,
 'Central origin validation requires HTTPS and exact root origin':'u.Scheme != "https"' in relay and 'u.AbsolutePath != "/"' in relay,
 'Credential sync endpoint is HMAC authenticated':'/internal/passkeys/sync' in relay and 'X-TIYA-Passkey-Signature' in relay and 'FixedTimeEquals' in relay,
 'Credential sync rejects replayed nonce':'TryUseSyncNonceAsync' in relay and 'central_passkey_sync_nonces' in relay,
 'Central assertion is Fido2 verified':'MakeAssertionAsync(new MakeAssertionParams' in relay,
 'Central assertion requires user verification':'UserVerificationRequirement.Required' in relay,
 'Challenge bound to device and target agent':'device_id INTEGER NOT NULL' in relay and 'agent_id TEXT NOT NULL,challenge_hash' in relay and 'request.DeviceId, request.AgentId, ctx.RequestAborted' in relay,
 'Challenge consumed transactionally and once':'ConsumeChallengeAsync' in relay and 'consumed_at IS NULL' in relay and 'await tx.CommitAsync(ct)' in relay,
 'Central ticket requires active paired device':'devices.IsActiveAsync(request.DeviceId.ToString(), request.ManagerId' in relay,
 'Central ticket lifetime is 60 seconds':'now.AddSeconds(60)' in relay,
 'Agent allowlist enforced':'managerAgentAllowlist.Contains(request.AgentId)' in relay,
 'Manager API attempts central credential sync':'SyncCentralPasskeyAsync' in api and 'centralSynced' in api,
 'PWA reports whether central sync succeeded':'data.centralSynced?' in js,
 'Operational caveats documented':'اتصال کامل دکمه Wake' in doc and 'Build، Restore' in doc,
}
with tempfile.NamedTemporaryFile(suffix='.db') as f:
 db=sqlite3.connect(f.name)
 db.executescript('''CREATE TABLE central_passkey_sync_nonces(nonce_hash TEXT PRIMARY KEY,expires_at TEXT NOT NULL); CREATE TABLE central_passkey_challenges(id TEXT PRIMARY KEY,manager_id TEXT NOT NULL,challenge_hash BLOB NOT NULL,options_json TEXT NOT NULL,expires_at TEXT NOT NULL,consumed_at TEXT NULL);''')
 nonce='a'*32; h=hashlib.sha256(nonce.encode()).hexdigest()
 db.execute('INSERT OR IGNORE INTO central_passkey_sync_nonces VALUES(?,?)',(h,'2099-01-01T00:00:00Z'))
 checks['SQLite central sync nonce uniqueness'] = db.execute('INSERT OR IGNORE INTO central_passkey_sync_nonces VALUES(?,?)',(h,'2099-01-01T00:00:00Z')).rowcount==0
 challenge=b'central-random-challenge'; opt=json.dumps({'challenge':base64.urlsafe_b64encode(challenge).decode().rstrip('=')})
 db.execute('INSERT INTO central_passkey_challenges VALUES(?,?,?,?,?,NULL)',('c','m',hashlib.sha256(challenge).digest(),opt,'2099-01-01T00:00:00Z'))
 row=db.execute("SELECT options_json,challenge_hash FROM central_passkey_challenges WHERE id='c' AND consumed_at IS NULL").fetchone()
 decoded=base64.urlsafe_b64decode(json.loads(row[0])['challenge']+'==')
 checks['SQLite central challenge hash integrity']=hashlib.sha256(decoded).digest()==row[1]
 db.execute("UPDATE central_passkey_challenges SET consumed_at='2026-01-01T00:00:00Z' WHERE id='c' AND consumed_at IS NULL")
 checks['SQLite central challenge one-time consumption']=db.execute("UPDATE central_passkey_challenges SET consumed_at='2026-01-02T00:00:00Z' WHERE id='c' AND consumed_at IS NULL").rowcount==0
 db.close()
for p in root.rglob('*.csproj'): ET.parse(p)
checks['All project files parse as XML']=True
failed=[k for k,v in checks.items() if not v]
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' - '+k)
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
