from pathlib import Path
import sqlite3, tempfile

root = Path(__file__).resolve().parents[1]
relay = (root / 'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
api = (root / 'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
checks = {
    'central device sync endpoint exists': 'MapPost("/internal/devices/sync"' in relay,
    'sync endpoint uses fixed-time HMAC validation': 'CryptographicOperations.FixedTimeEquals(expected, supplied)' in relay,
    'sync messages have bounded clock skew': 'Math.Abs(now - request.IssuedAt) > 120_000' in relay,
    'persistent device authorization table exists': 'manager_device_authorizations' in relay,
    'older revisions cannot overwrite newer state': 'WHERE excluded.revision>manager_device_authorizations.revision' in relay,
    'manager WebSocket requires active device': relay.count('deviceStore.IsActiveAsync(ticket.DeviceId, ticket.ManagerId') == 4,
    'pair operation syncs active device': 'SyncRelayDeviceAsync(relayOriginText, relayDeviceSyncSecret, ownerId!, deviceId, true, 1)' in api,
    'revoke operation durably queues inactive device revision': "VALUES($d,$m,0,$r,'pending'" in api and 'authRevision' in api,
    'sync secret requires 256 bits on Relay': 'deviceSyncSecret.Length != 32' in relay,
    'sync secret requires 256 bits on Manager API': 'relayDeviceSyncSecret.Length != 32' in api,
    'WSS origin converted to HTTPS for sync': '.Replace("wss://","https://"' in api,
    'documentation states WebAuthn is not yet implemented': 'Passkey/WebAuthn هنوز پیاده‌سازی نشده است' in (root / 'docs/STAGE40_CENTRAL_DEVICE_AUTH_FA.md').read_text(encoding='utf-8'),
}
# Exercise the exact monotonic UPSERT semantics in SQLite, independent of .NET availability.
with tempfile.NamedTemporaryFile(suffix='.db') as f:
    db = sqlite3.connect(f.name)
    db.execute('CREATE TABLE manager_device_authorizations(device_id INTEGER PRIMARY KEY, manager_id TEXT NOT NULL, is_active INTEGER NOT NULL, revision INTEGER NOT NULL, last_nonce_hash TEXT NOT NULL, updated_at INTEGER NOT NULL)')
    sql = '''INSERT INTO manager_device_authorizations(device_id,manager_id,is_active,revision,last_nonce_hash,updated_at)
             VALUES(?,?,?,?,?,?) ON CONFLICT(device_id) DO UPDATE SET manager_id=excluded.manager_id,is_active=excluded.is_active,revision=excluded.revision,last_nonce_hash=excluded.last_nonce_hash,updated_at=excluded.updated_at
             WHERE excluded.revision>manager_device_authorizations.revision'''
    db.execute(sql, (7,'42',1,100,'h1',100))
    db.execute(sql, (7,'42',0,200,'h2',200))
    db.execute(sql, (7,'42',1,150,'h3',150))
    active, revision = db.execute('SELECT is_active,revision FROM manager_device_authorizations WHERE device_id=7').fetchone()
    checks['SQLite rejects stale activation after revocation'] = (active, revision) == (0, 200)
    db.close()
failed = [name for name, ok in checks.items() if not ok]
for name, ok in checks.items(): print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
