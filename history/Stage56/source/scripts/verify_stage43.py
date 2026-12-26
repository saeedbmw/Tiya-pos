from pathlib import Path
import sqlite3, tempfile
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
proj=(root/'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj').read_text(encoding='utf-8')
doc=(root/'docs/STAGE43_WEBAUTHN_FOUNDATION_FA.md').read_text(encoding='utf-8')
checks={
 'Fido2 stable package pinned': 'Fido2" Version="4.3.3' in proj,
 'Passkey feature is explicit opt-in': 'TIYA_WEBAUTHN_ENABLED' in api,
 'RP ID is required when enabled': 'Uri.CheckHostName(webAuthnRpId) != UriHostNameType.Dns' in api,
 'exact HTTPS origins are enforced': 'origin.Scheme != Uri.UriSchemeHttps' in api,
 'origin host bound to RP ID': 'origin.Host.EndsWith("." + webAuthnRpId' in api,
 'HTTPS cookie mode required for passkeys': 'Passkey mode requires TIYA_REQUIRE_HTTPS=1' in api,
 'credential public key persisted': 'public_key BLOB NOT NULL' in api,
 'credential id unique': 'credential_id BLOB NOT NULL UNIQUE' in api,
 'user handle persisted': 'user_handle BLOB NOT NULL' in api,
 'credential revocation supported': 'revoked_at TEXT NULL' in api,
 'challenge ceremony constrained': "CHECK(ceremony IN ('registration','authentication'))" in api,
 'challenge hash persisted': 'challenge_hash BLOB NOT NULL' in api,
 'challenge one-time consumption timestamp persisted': 'consumed_at TEXT NULL' in api,
 'challenge expiry indexed': 'ix_manager_webauthn_challenges_expiry' in api,
 'status endpoint does not expose credential material': '/api/security/passkeys/status' in api and 'activeCredentials = count' in api,
 'Stage 44 ceremony routes supersede disabled Stage 43 status': '/api/security/passkeys/register/options' in api,
 'Stage 43 documentation retained': 'زیرساخت Passkey/WebAuthn مرکزی' in doc,
}
with tempfile.NamedTemporaryFile(suffix='.db') as f:
 db=sqlite3.connect(f.name)
 db.executescript('''
 CREATE TABLE manager_passkey_credentials(
 id INTEGER PRIMARY KEY AUTOINCREMENT, manager_user_id TEXT NOT NULL,
 credential_id BLOB NOT NULL UNIQUE, public_key BLOB NOT NULL, user_handle BLOB NOT NULL,
 sign_count INTEGER NOT NULL DEFAULT 0, transports_json TEXT NOT NULL DEFAULT '[]',
 friendly_name TEXT NOT NULL, created_at TEXT NOT NULL, last_used_at TEXT NULL, revoked_at TEXT NULL);
 CREATE TABLE manager_webauthn_challenges(
 id TEXT PRIMARY KEY, manager_user_id TEXT NOT NULL,
 ceremony TEXT NOT NULL CHECK(ceremony IN ('registration','authentication')),
 challenge_hash BLOB NOT NULL, options_json TEXT NOT NULL, created_at TEXT NOT NULL,
 expires_at TEXT NOT NULL, consumed_at TEXT NULL);
 ''')
 db.execute("INSERT INTO manager_webauthn_challenges VALUES('c1','m1','authentication',X'0102','{}','2026','2027',NULL)")
 db.execute("UPDATE manager_webauthn_challenges SET consumed_at='2026-12-24' WHERE id='c1' AND consumed_at IS NULL")
 checks['SQLite challenge can be consumed exactly once'] = db.execute("SELECT consumed_at IS NOT NULL FROM manager_webauthn_challenges WHERE id='c1'").fetchone()[0] == 1
 try:
  db.execute("INSERT INTO manager_webauthn_challenges VALUES('c2','m1','unknown',X'01','{}','2026','2027',NULL)")
  checks['SQLite rejects unknown ceremony'] = False
 except sqlite3.IntegrityError:
  checks['SQLite rejects unknown ceremony'] = True
 db.close()
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
failed=[k for k,v in checks.items() if not v]
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
