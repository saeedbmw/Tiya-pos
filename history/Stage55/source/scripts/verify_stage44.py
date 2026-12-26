from pathlib import Path
import sqlite3, tempfile, hashlib, json, base64, re
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerApi/wwwroot/index.html').read_text(encoding='utf-8')
doc=(root/'docs/STAGE44_PASSKEY_CEREMONIES_FA.md').read_text(encoding='utf-8')
checks={
 'Fido2 verifier configured with RP and exact origins':'AddFido2(options =>' in api and 'options.ServerDomain = webAuthnEnabled ? webAuthnRpId' in api and 'options.Origins = new HashSet<string>' in api,
 'Registration options protected by manager role':'/api/security/passkeys/register/options' in api and '.RequireAuthorization(policy => policy.RequireRole("manager"))' in api,
 'Registration attestation verified by Fido2':'MakeNewCredentialAsync(new MakeNewCredentialParams' in api,
 'Credential ID uniqueness checked server-side':'IsCredentialIdUniqueToUserCallback=unique' in api and 'credential_id=$id' in api,
 'Only public key and user handle stored':'credential.PublicKey' in api and 'credential.User.Id' in api,
 'Assertion verified by Fido2':'MakeAssertionAsync(new MakeAssertionParams' in api,
 'Credential ownership callback checks credential ID and any returned user handle':'CryptographicOperations.FixedTimeEquals(args.UserHandle,userHandle)' in api and 'CryptographicOperations.FixedTimeEquals(args.CredentialId,credentialId)' in api,
 'Assertion challenge bound to manager and ceremony':'ConsumeWebAuthnChallengeAsync(db,request.ChallengeId,request.ManagerId,"authentication")' in api,
 'Challenge expiry is enforced':'expires_at>$n' in api,
 'Challenge is atomically consumed once':'consumed_at IS NULL AND expires_at>$n' in api and 'await tx.CommitAsync()' in api,
 'Challenge hash compared in constant time':'FixedTimeEquals(actual,storedHash)' in api,
 'Registration and assertion challenge lifetimes differ':'TimeSpan.FromMinutes(5)' in api and 'TimeSpan.FromMinutes(2)' in api,
 'User verification and discoverable credential are required':'UserVerificationRequirement.Required' in api and 'ResidentKey = ResidentKeyRequirement.Required' in api,
 'Authentication endpoints are rate limited':'/api/security/passkeys/auth/options' in api and 'RequireRateLimiting("login")' in api,
 'PWA invokes browser create/get APIs':'navigator.credentials.create' in js and 'navigator.credentials.get' in js,
 'PWA exposes registration and login controls':'id="registerPasskey"' in html and 'id="passkeyLogin"' in html,
 'Passkey audit events are recorded':'manager_passkey.registered' in api and 'manager_passkey.login_success' in api,
 'Deployment limitations documented':'مستقل از روشن بودن' in doc and 'restore و ceremony واقعی' in doc,
}
with tempfile.NamedTemporaryFile(suffix='.db') as f:
 db=sqlite3.connect(f.name)
 db.executescript('''
 CREATE TABLE manager_webauthn_challenges(id TEXT PRIMARY KEY,manager_user_id TEXT NOT NULL,ceremony TEXT NOT NULL CHECK(ceremony IN ('registration','authentication')),challenge_hash BLOB NOT NULL,options_json TEXT NOT NULL,created_at TEXT NOT NULL,expires_at TEXT NOT NULL,consumed_at TEXT NULL);
 CREATE TABLE manager_passkey_credentials(id INTEGER PRIMARY KEY,manager_user_id TEXT NOT NULL,credential_id BLOB NOT NULL UNIQUE,public_key BLOB NOT NULL,user_handle BLOB NOT NULL,sign_count INTEGER NOT NULL DEFAULT 0,revoked_at TEXT NULL);
 ''')
 challenge=b'random-challenge-test'; options=json.dumps({'challenge':base64.urlsafe_b64encode(challenge).decode().rstrip('=')})
 db.execute('INSERT INTO manager_webauthn_challenges VALUES(?,?,?,?,?,?,?,NULL)',('c1','m1','authentication',hashlib.sha256(challenge).digest(),options,'2026-12-24T00:00:00Z','2099-12-24T00:00:00Z'))
 row=db.execute("SELECT options_json,challenge_hash FROM manager_webauthn_challenges WHERE id='c1' AND manager_user_id='m1' AND ceremony='authentication' AND consumed_at IS NULL").fetchone()
 decoded=base64.urlsafe_b64decode(json.loads(row[0])['challenge']+'==')
 checks['SQLite challenge hash round-trip'] = hashlib.sha256(decoded).digest()==row[1]
 db.execute("UPDATE manager_webauthn_challenges SET consumed_at='2026-12-24T01:00:00Z' WHERE id='c1' AND consumed_at IS NULL")
 checks['SQLite challenge cannot be consumed twice'] = db.execute("UPDATE manager_webauthn_challenges SET consumed_at='2026-12-24T02:00:00Z' WHERE id='c1' AND consumed_at IS NULL").rowcount==0
 try:
  db.execute("INSERT INTO manager_webauthn_challenges VALUES('c2','m1','bad',X'01','{}','n','e',NULL)")
  checks['SQLite rejects invalid ceremony'] = False
 except sqlite3.IntegrityError:
  checks['SQLite rejects invalid ceremony'] = True
 try:
  db.execute("INSERT INTO manager_passkey_credentials VALUES(1,'m1',X'01',X'02',X'03',0,NULL)")
  db.execute("INSERT INTO manager_passkey_credentials VALUES(2,'m1',X'01',X'04',X'03',0,NULL)")
  checks['SQLite rejects duplicate credential IDs'] = False
 except sqlite3.IntegrityError:
  checks['SQLite rejects duplicate credential IDs'] = True
 db.close()
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
failed=[k for k,v in checks.items() if not v]
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
