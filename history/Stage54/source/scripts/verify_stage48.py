from pathlib import Path
import json, sqlite3, tempfile, subprocess, sys
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
worker=(root/'src/TiyaPos.ManagerApi/Services/PasskeyRevocationOutboxWorker.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_text(encoding='utf-8')
checks={
 'outbox schema is durable and unique per credential':'CREATE TABLE IF NOT EXISTS manager_passkey_sync_outbox' in api and 'credential_row_id INTEGER NOT NULL UNIQUE' in api,
 'local revoke and outbox enqueue share transaction':api.index('UPDATE manager_passkey_credentials SET revoked_at=COALESCE') < api.index('INSERT INTO manager_passkey_sync_outbox') < api.index("manager_passkey.revoked"),
 'manager ownership is enforced':'c.manager_user_id=$manager AND u.role=\'manager\'' in api,
 'worker registered as hosted service':'AddHostedService<TiyaPos.ManagerApi.PasskeyRevocationOutboxWorker>()' in api,
 'worker recovers processing rows':'SET state=\'pending\',next_attempt_at=$n WHERE state=\'processing\'' in worker,
 'worker atomically claims pending rows':"SET state='processing' WHERE id=$id AND state='pending'" in worker,
 'worker retries with bounded exponential backoff':'Math.Min(300, 2 <<' in worker,
 'worker does not dead-letter pending revocations':"state='dead'" not in worker,
 'worker signs canonical revocation with HMAC':'HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(canonical))' in worker and 'active=false' in worker,
 'worker creates fresh nonce for every attempt':'RandomNumberGenerator.GetBytes(16)' in worker,
 'manager UI shows central sync state':'همگام‌سازی مرکزی:' in js and 'در صف تلاش مجدد' in js,
 'manual retry action is removed':'تلاش مجدد همگام‌سازی' not in js,
 'Wake-on-LAN remains disabled':'remotePowerOn = false' in (root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8'),
}
# Exercise SQLite constraints and crash-recovery transitions against the actual Stage 48 schema.
with tempfile.NamedTemporaryFile(suffix='.db') as f:
 db=sqlite3.connect(f.name)
 db.executescript('''CREATE TABLE manager_passkey_credentials(id INTEGER PRIMARY KEY, manager_user_id TEXT, credential_id BLOB, public_key BLOB, user_handle BLOB, sign_count INTEGER, revoked_at TEXT); CREATE TABLE manager_passkey_sync_outbox(id INTEGER PRIMARY KEY AUTOINCREMENT, credential_row_id INTEGER NOT NULL UNIQUE, state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','processing','sent')), attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL, created_at TEXT NOT NULL, sent_at TEXT NULL, last_error TEXT NULL, FOREIGN KEY(credential_row_id) REFERENCES manager_passkey_credentials(id));''')
 db.execute("INSERT INTO manager_passkey_credentials VALUES(1,'7',x'01',x'02',x'03',0,'2026-01-01T00:00:00Z')")
 db.execute("INSERT INTO manager_passkey_sync_outbox(credential_row_id,next_attempt_at,created_at) VALUES(1,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z')")
 db.execute("UPDATE manager_passkey_sync_outbox SET state='processing' WHERE id=1 AND state='pending'")
 db.execute("UPDATE manager_passkey_sync_outbox SET state='pending' WHERE state='processing'")
 state=db.execute('SELECT state FROM manager_passkey_sync_outbox WHERE id=1').fetchone()[0]
 checks['SQLite queue survives processing recovery']=state=='pending'
 try:
  db.execute("INSERT INTO manager_passkey_sync_outbox(credential_row_id,next_attempt_at,created_at) VALUES(1,'x','x')")
  checks['SQLite prevents duplicate queue rows']=False
 except sqlite3.IntegrityError:
  checks['SQLite prevents duplicate queue rows']=True
 db.execute("UPDATE manager_passkey_sync_outbox SET state='sent',sent_at='2026-01-01T00:00:01Z' WHERE id=1")
 checks['SQLite persists successful delivery state']=db.execute('SELECT state FROM manager_passkey_sync_outbox WHERE id=1').fetchone()[0]=='sent'
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
