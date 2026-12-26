from pathlib import Path
import sqlite3, subprocess, sys
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
pwa=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
css=(root/'src/TiyaPos.ManagerPwa/styles.css').read_text(encoding='utf-8')
checks={
 'manager settings form includes store name and receipt title':'settingStoreName' in html and 'settingReceiptTitle' in html,
 'threshold is bounded in UI':'min="0" max="100000"' in html,
 'payment methods are independently editable':all(x in html for x in ['settingCash','settingCard','settingDebt']),
 'PWA reads central settings before enabling writes':'storeSettingsLoaded' in pwa and "request('/api/manager/store-settings')" in pwa,
 'save uses the last observed revision':'expectedRevision:storeSettingsRevision' in pwa,
 'save sends only the supported settings contract':all(x in pwa for x in ['currencyDisplay:\'تومان\'','lowStockThreshold:Number','cashEnabled:$(']),
 'client rejects invalid values before submission':'!payload.cashEnabled&&!payload.cardEnabled&&!payload.debtEnabled' in pwa and 'Number.isInteger(payload.lowStockThreshold)' in pwa,
 'client handles revision conflict without replacing form values':'error.status===409' in pwa and 'مقادیر فعلی فرم حفظ شده‌اند' in pwa,
 'save is protected by the shared CSRF-aware request helper':"request('/api/manager/store-settings',{method:'POST'" in pwa and "headers['X-TIYA-CSRF']" in pwa,
 'server write endpoint remains manager-only':"}).RequireAuthorization(policy => policy.RequireRole(\"manager\"));" in api and "app.MapPost(\"/api/manager/store-settings\"" in api,
 'server validates payment methods and currency':'request.CurrencyDisplay != "تومان"' in api and '(!request.CashEnabled && !request.CardEnabled && !request.DebtEnabled)' in api,
 'server rejects stale revision and uses transaction':'current != request.ExpectedRevision' in api and 'BeginTransactionAsync()' in api and 'Results.Conflict' in api,
 'server persists audit event':"store_settings.synced_from_manager" in api and 'audit.ExecuteNonQueryAsync()' in api,
 'source PWA and served API copy are identical':(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_bytes()==(root/'src/TiyaPos.ManagerPwa/app.js').read_bytes(),
 'both deployed HTML copies include the editor':(root/'src/TiyaPos.ManagerApi/wwwroot/index.html').read_bytes()==(root/'src/TiyaPos.ManagerPwa/index.html').read_bytes(),
 'editor responsive styles exist':'.settings-grid' in css and '@media(max-width:520px)' in css,
 'remote access/passkey remain opt-in and remote power-on disabled':'TIYA_V1_REMOTE_ACCESS_ENABLED' in api and 'TIYA_V1_PASSKEY_ENABLED' in api and 'remotePowerOn = false' in api,
}
# Simulate first write, successful update, stale-write conflict and preservation.
db=sqlite3.connect(':memory:')
db.execute("CREATE TABLE store_settings(settings_key TEXT PRIMARY KEY,settings_json TEXT NOT NULL,revision INTEGER NOT NULL CHECK(revision>0),updated_by TEXT NOT NULL)")
def save(expected, value):
 row=db.execute("SELECT revision FROM store_settings WHERE settings_key='store'").fetchone(); current=row[0] if row else 0
 if current!=expected:return False,current
 rev=current+1
 db.execute("INSERT INTO store_settings(settings_key,settings_json,revision,updated_by) VALUES('store',?,?,?) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by WHERE store_settings.revision=?",(value,rev,'manager',expected))
 return True,rev
checks['first-write with revision zero succeeds']=save(0,'initial')==(True,1)
checks['current revision update succeeds']=save(1,'updated')==(True,2)
checks['stale revision is rejected']=save(1,'stale')==(False,2)
checks['stale write preserves latest settings']=db.execute("SELECT settings_json,revision FROM store_settings WHERE settings_key='store'").fetchone()==('updated',2)
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()):sys.exit(1)
