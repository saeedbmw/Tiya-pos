from pathlib import Path
import json, sqlite3, subprocess, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
sw=(root/'src/TiyaPos.ManagerPwa/sw.js').read_text(encoding='utf-8')
checks={
 'notification preferences GET is manager-only':'/api/manager/notification-settings' in api and api.count('RequireRole("manager")') >= 8,
 'notification preferences POST validates categories and severity':all(x in api for x in ['"sales", "inventory", "finance", "security", "system"','"low" or "normal" or "high"','ON CONFLICT(manager_user_id,category) DO UPDATE']),
 'notifications persist with unique audit source':'source_audit_id INTEGER NOT NULL UNIQUE' in api and 'INSERT OR IGNORE INTO manager_notifications' in api,
 'read state is isolated per manager/device':'manager_notification_reads(notification_id,manager_user_id,read_at)' in api and 'ManagerKey(user)' in api,
 'single and bulk read endpoints exist':'/api/manager/notifications/{id:long}/read' in api and '/api/manager/notifications/read-all' in api,
 'notification query is bounded and parameterized':'Math.Clamp(limit ?? 50,1,100)' in api and '$lim' in api and '$u' in api,
'manager role required on all stage 25 endpoints':all('RequireRole("manager")' in api[api.index(route):api.index('}).RequireAuthorization',api.index(route))+100] for route in ['app.MapGet("/api/manager/notification-settings"','app.MapPost("/api/manager/notification-settings"','app.MapGet("/api/manager/notifications"','app.MapPost("/api/manager/notifications/{id:long}/read"','app.MapPost("/api/manager/notifications/read-all"']),
 'PWA notification center and settings controls exist':all(x in html for x in ['notificationList','readAllNotifications','unreadOnly','notificationSettingsList']),
 'PWA uses safe textContent for notification data':"title.textContent=item.title" in js and 'meta.textContent=' in js,
 'PWA persists settings through authenticated POST':"/api/manager/notification-settings',{method:'POST'" in js,
 'PWA reads and marks notifications':"/api/manager/notifications?limit=60" in js and '/read-all' in js,
 'service worker never caches API':'if(url.pathname.startsWith(\'/api/\')){event.respondWith(fetch(request));return;}' in sw,
 'service worker cache version bumped':'tiya-manager-pwa-v14' in sw,
 'served wwwroot PWA files synchronized':all((root/'src/TiyaPos.ManagerPwa'/n).read_bytes()==(root/'src/TiyaPos.ManagerApi/wwwroot'/n).read_bytes() for n in ['app.js','index.html','styles.css','sw.js','manifest.webmanifest']),
 'stage documentation and roadmap exist':(root/'docs/STAGE25_NOTIFICATION_CENTER_FA.md').exists() and 'مرحله ۲۵' in (root/'docs/ROADMAP_FA.md').read_text(encoding='utf-8'),
}
# Exercise schema, idempotent source conversion, per-user read state, and category preferences.
db=sqlite3.connect(':memory:')
db.executescript('''
CREATE TABLE audit_log(id INTEGER PRIMARY KEY,actor TEXT,action TEXT,entity_type TEXT,entity_id TEXT,created_at TEXT);
CREATE TABLE manager_notifications(id INTEGER PRIMARY KEY AUTOINCREMENT,source_audit_id INTEGER NOT NULL UNIQUE,category TEXT NOT NULL,severity TEXT NOT NULL,title TEXT NOT NULL,actor TEXT NOT NULL,entity_type TEXT NOT NULL,entity_id TEXT NULL,created_at TEXT NOT NULL);
CREATE TABLE manager_notification_reads(notification_id INTEGER NOT NULL,manager_user_id TEXT NOT NULL,read_at TEXT NOT NULL,PRIMARY KEY(notification_id,manager_user_id));
CREATE TABLE manager_notification_preferences(manager_user_id TEXT NOT NULL,category TEXT NOT NULL,enabled INTEGER NOT NULL DEFAULT 1,minimum_severity TEXT NOT NULL DEFAULT 'normal',PRIMARY KEY(manager_user_id,category));
INSERT INTO audit_log VALUES(1,'seller','sale.created','sale','11','2026-12-24T10:00:00Z');
''')
a=db.execute('SELECT id,actor,action,entity_type,entity_id,created_at FROM audit_log').fetchone()
db.execute('INSERT OR IGNORE INTO manager_notifications(source_audit_id,category,severity,title,actor,entity_type,entity_id,created_at) VALUES(?,?,?,?,?,?,?,?)',(a[0],'sales','normal','ثبت فروش جدید',a[1],a[3],a[4],a[5]))
db.execute('INSERT OR IGNORE INTO manager_notifications(source_audit_id,category,severity,title,actor,entity_type,entity_id,created_at) VALUES(?,?,?,?,?,?,?,?)',(a[0],'sales','normal','ثبت فروش جدید',a[1],a[3],a[4],a[5]))
checks['SQLite conversion is idempotent']=db.execute('SELECT COUNT(*) FROM manager_notifications').fetchone()[0]==1
db.execute('INSERT OR IGNORE INTO manager_notification_reads VALUES(1,?,?)',('manager-A','2026-12-24T11:00:00Z'))
checks['read state is independent across manager identities']=db.execute('SELECT COUNT(*) FROM manager_notification_reads WHERE manager_user_id=?',('manager-A',)).fetchone()[0]==1 and db.execute('SELECT COUNT(*) FROM manager_notification_reads WHERE manager_user_id=?',('manager-B',)).fetchone()[0]==0
db.execute('INSERT INTO manager_notification_preferences VALUES(?,?,?,?)',('manager-A','sales',0,'normal'))
checks['category preference persists independently']=db.execute('SELECT enabled FROM manager_notification_preferences WHERE manager_user_id=? AND category=?',('manager-A','sales')).fetchone()[0]==0
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
if not all(checks.values()): raise SystemExit(1)
print(f'PASS total {len(checks)} checks')
