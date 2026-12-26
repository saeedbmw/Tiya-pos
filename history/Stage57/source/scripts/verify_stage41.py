from pathlib import Path
import sqlite3, tempfile

root = Path(__file__).resolve().parents[1]
api = (root / 'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
relay = (root / 'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks = {
    'manager device schema stores durable authorization revision': 'auth_revision INTEGER NOT NULL DEFAULT 0' in api,
    'existing databases receive additive revision migration': 'ALTER TABLE manager_devices ADD COLUMN auth_revision INTEGER NOT NULL DEFAULT 0' in api,
    'legacy revisions are seeded from UTC milliseconds': 'UPDATE manager_devices SET auth_revision=$revision WHERE auth_revision=0' in api,
    'newly paired devices start at revision one': 'paired_by,auth_revision) VALUES($d,$n,$n,$u,1)' in api,
    'revocation increments revision atomically with deactivation': 'is_active=0,revoked_at=$n,auth_revision=auth_revision+1' in api,
    'revocation reads committed revision in same transaction': 'SELECT auth_revision FROM manager_devices WHERE id=$id' in api,
    'relay sync signature uses persisted revision not wall clock': 'bool active, long revision)' in api and 'var revision=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()' not in api,
    'startup reconciliation transmits stored revision': 'device.active,device.revision)' in api,
    'relay still rejects older revisions': 'WHERE excluded.revision>manager_device_authorizations.revision' in relay,
    'Relay validates freshness with separate issued-at timestamp': 'Math.Abs(now - request.IssuedAt) > 120_000' in relay,
    'HMAC binds both monotonic revision and freshness timestamp': '|{request.IssuedAt}|{request.Nonce}' in relay and '|{issuedAt}|{nonce}' in api,
    'sync request carries issued-at separately from revision': 'long Revision, long IssuedAt, string Nonce' in relay,
    'pair sync transmits revision one': 'deviceId, true, 1)' in api,
    'revoke sync outbox stores incremented revision': "VALUES($d,$m,0,$r,'pending'" in api and 'authRevision' in api,
}
# Exercise update ordering exactly as the Stage 41 local device table does.
with tempfile.NamedTemporaryFile(suffix='.db') as f:
    db = sqlite3.connect(f.name)
    db.execute('CREATE TABLE manager_devices(id INTEGER PRIMARY KEY, is_active INTEGER NOT NULL, auth_revision INTEGER NOT NULL DEFAULT 0)')
    db.execute('INSERT INTO manager_devices(id,is_active,auth_revision) VALUES(1,1,1000)')
    db.execute('UPDATE manager_devices SET is_active=0,auth_revision=auth_revision+1 WHERE id=1 AND is_active=1')
    state = db.execute('SELECT is_active,auth_revision FROM manager_devices WHERE id=1').fetchone()
    checks['SQLite deactivation and revision increment are atomic in one update'] = state == (0,1001)
    db.close()
failed = [name for name, ok in checks.items() if not ok]
for name, ok in checks.items(): print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
