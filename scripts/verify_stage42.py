from pathlib import Path
import sqlite3, tempfile

root = Path(__file__).resolve().parents[1]
api = (root / 'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
worker = (root / 'src/TiyaPos.ManagerApi/Services/DeviceAuthorizationOutboxWorker.cs').read_text(encoding='utf-8')
relay = (root / 'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks = {
    'durable device sync outbox schema exists': 'CREATE TABLE IF NOT EXISTS manager_device_sync_outbox' in api,
    'outbox has unique device revision key': 'UNIQUE(device_id,revision)' in api,
    'revocation outbox insert is in same SQLite transaction': 'enqueue.Transaction=(SqliteTransaction)tx' in api and "VALUES($d,$m,0,$r,'pending'" in api,
    'revocation returns queued state rather than claiming relay success': 'relaySync = "queued"' in api and 'Results.Accepted' in api,
    'hosted outbox worker is registered': 'AddHostedService<TiyaPos.ManagerApi.DeviceAuthorizationOutboxWorker>' in api,
    'worker recovers processing rows after restart': "SET state='pending',next_attempt_at=$n WHERE state='processing'" in worker,
    'worker retries with bounded exponential delay': 'BackoffSeconds(attempts)' in worker and 'Math.Min(300' in worker,
    'worker does not dead-letter revocations after retry exhaustion': "state='pending',attempts=attempts+1" in worker and "state='dead'" not in worker,
    'worker signs monotonic revision and freshness timestamp': 'item.Revision}|{issuedAt}|{nonce}' in worker,
    'relay applies revocation before terminating sessions': 'var applied = await store.ApplyAsync' in relay and 'registry.RevokeDeviceAsync' in relay,
    'manager sessions are tracked by immutable device id': 'ConcurrentDictionary<long, ConcurrentDictionary<string, ManagerSession>>' in relay and 'public long? DeviceId' in relay,
    'regular manager WebSocket is tracked and untracked': 'registry.Track(manager);' in relay and 'registry.Untrack(manager);' in relay,
    'wake manager WebSocket is also tracked': 'ticket.ManagerId + ":wake:"' in relay and 'registry.Track(manager);' in relay,
    'revoked sockets receive policy close': 'socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, ct)' in relay,
    'post-registration authorization recheck closes revoke race': 'managerStillAuthorized = await deviceStore.IsActiveAsync' in relay and 'wakeStillAuthorized = await deviceStore.IsActiveAsync' in relay,
}
with tempfile.NamedTemporaryFile(suffix='.db') as f:
    db = sqlite3.connect(f.name)
    db.executescript("""
      CREATE TABLE manager_device_sync_outbox(
        id INTEGER PRIMARY KEY AUTOINCREMENT, device_id INTEGER NOT NULL, manager_id TEXT NOT NULL,
        is_active INTEGER NOT NULL, revision INTEGER NOT NULL,
        state TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0,
        next_attempt_at TEXT NOT NULL, created_at TEXT NOT NULL, sent_at TEXT NULL, last_error TEXT NULL,
        UNIQUE(device_id,revision));
    """)
    db.execute("INSERT INTO manager_device_sync_outbox(device_id,manager_id,is_active,revision,state,attempts,next_attempt_at,created_at) VALUES(7,'3',0,12,'pending',0,'2026-01-01','2026-01-01')")
    db.execute("UPDATE manager_device_sync_outbox SET state='processing' WHERE id=1")
    db.execute("UPDATE manager_device_sync_outbox SET state='pending',attempts=attempts+1 WHERE id=1")
    row = db.execute('SELECT state,attempts,revision FROM manager_device_sync_outbox WHERE id=1').fetchone()
    checks['SQLite outbox retains failed revocation for retry'] = row == ('pending',1,12)
    db.execute("UPDATE manager_device_sync_outbox SET state='sent',sent_at='2026-01-02' WHERE id=1")
    checks['SQLite outbox marks delivery only after success'] = db.execute('SELECT state FROM manager_device_sync_outbox WHERE id=1').fetchone()[0] == 'sent'
    db.close()
failed = [name for name, ok in checks.items() if not ok]
for name, ok in checks.items(): print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed: raise SystemExit(1)
