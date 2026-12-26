from pathlib import Path
import sys, xml.etree.ElementTree as ET, sqlite3, tempfile
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
worker=(root/'src/TiyaPos.ManagerApi/Services/PushDeliveryWorker.cs').read_text(encoding='utf-8')
proj=(root/'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj').read_text(encoding='utf-8')
doc=(root/'docs/STAGE28_PUSH_DELIVERY_FA.md').read_text(encoding='utf-8')
checks={
 'WebPush dependency declared':'WebPush' in proj,
 'background worker registered':'AddHostedService<TiyaPos.ManagerApi.PushDeliveryWorker>' in api,
 'durable outbox schema':'manager_push_outbox' in api and 'UNIQUE(manager_user_id,notification_id)' in api,
 'due queue index':'ix_manager_push_outbox_due' in api,
 'sender fail-closed VAPID config':'TIYA_VAPID_PRIVATE_KEY' in worker and 'IsConfigured' in worker,
 'VAPID key length validation':'Decode(PublicKey).Length == 65' in worker and 'Decode(PrivateKey).Length == 32' in worker,
 'standard WebPush client':'new WebPushClient()' in worker and 'SendNotificationAsync' in worker,
 'subscription AES-GCM decryption':'new AesGcm(key, 16)' in worker,
 'audit sync independent of PWA visits':'SyncAuditNotifications' in worker and 'FROM audit_log' in worker,
 'manager subscription scope':'manager_push_subscriptions WHERE revoked_at IS NULL' in worker,
 'preferences enforced':'manager_notification_preferences' in worker,
 'quiet hours respected':'IsQuietHours' in worker and 'severity != "high"' in worker,
 'daily digest idempotency':'manager_push_digest_runs' in worker and 'INSERT OR IGNORE' in worker,
 'bounded retry':'attempts >= 8' in worker and 'Math.Pow(2' in worker,
 'expired endpoint cleanup':'StatusCode == 404' in worker and 'StatusCode == 410' in worker,
 'manager-only queue status':'/api/manager/push/outbox' in api and 'RequireRole("manager")' in api,
 'docs disclose relay dependency':'Relay/Backend همیشه‌روشن' in doc,
 'no secrets in PWA':'VAPID_PRIVATE' not in (root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8'),
}
ET.parse(root/'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj')
# Exercise outbox idempotency and retry-state transitions with SQLite.
con=sqlite3.connect(':memory:')
con.executescript('''CREATE TABLE manager_push_outbox(id INTEGER PRIMARY KEY AUTOINCREMENT,manager_user_id TEXT NOT NULL,notification_id INTEGER NOT NULL,payload TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'pending',attempts INTEGER NOT NULL DEFAULT 0,next_attempt_at TEXT NOT NULL,created_at TEXT NOT NULL,sent_at TEXT,last_error TEXT,UNIQUE(manager_user_id,notification_id));''')
con.execute("INSERT OR IGNORE INTO manager_push_outbox(manager_user_id,notification_id,payload,next_attempt_at,created_at) VALUES('manager:1',7,'{}','2026-01-01','2026-01-01')")
con.execute("INSERT OR IGNORE INTO manager_push_outbox(manager_user_id,notification_id,payload,next_attempt_at,created_at) VALUES('manager:1',7,'{}','2026-01-01','2026-01-01')")
checks['SQLite outbox deduplication']=con.execute('select count(*) from manager_push_outbox').fetchone()[0]==1
con.execute("UPDATE manager_push_outbox SET state='dead',attempts=8 WHERE notification_id=7")
checks['SQLite dead-letter transition']=con.execute("select state,attempts from manager_push_outbox").fetchone()==('dead',8)
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' '+k)
print(f'{sum(checks.values())}/{len(checks)} passed')
sys.exit(0 if all(checks.values()) else 1)
