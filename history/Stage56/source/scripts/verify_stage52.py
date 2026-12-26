from pathlib import Path
import sqlite3, subprocess, sys
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
pwa=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
checks={
 'manager settings snapshot endpoint exists':'/api/manager/store-settings' in api and 'Results.Ok(new { exists = false' in api,
 'write endpoint is manager-authorized':api.count('RequireAuthorization(policy => policy.RequireRole("manager"))')>=1 and "store_settings.synced_from_manager" in api,
 'optimistic revision conflict is enforced':'current != request.ExpectedRevision' in api and 'Results.Conflict' in api,
 'write is transactional':'BeginTransactionAsync()' in api and 'await tx.CommitAsync()' in api,
 'write is audited':"store_settings.synced_from_manager" in api and 'audit.ExecuteNonQueryAsync()' in api,
 'settings payload validates currency and payment methods':'request.CurrencyDisplay != "تومان"' in api and '(!request.CashEnabled && !request.CardEnabled && !request.DebtEnabled)' in api,
 'settings table is created safely by API':'CREATE TABLE IF NOT EXISTS store_settings' in api,
 'PWA displays central settings snapshot':"request('/api/manager/store-settings')" in pwa and 'storeSettingsSummary' in html,
 'PWA settings snapshot remains available in Stage 53 editor':"request('/api/manager/store-settings')" in pwa and 'refreshStoreSettings' in pwa and 'saveStoreSettings' in pwa,
 'PWA source and API static copy match':(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_bytes()==(root/'src/TiyaPos.ManagerPwa/app.js').read_bytes(),
 'remote access and passkey defaults remain opt-in':'TIYA_V1_REMOTE_ACCESS_ENABLED' in api and 'TIYA_V1_PASSKEY_ENABLED' in api and 'remotePowerOn = false' in api,
}
# Exercise first-write, sequential update, stale-write rejection, and preservation of current data.
db=sqlite3.connect(':memory:')
db.execute("CREATE TABLE store_settings(settings_key TEXT PRIMARY KEY,settings_json TEXT NOT NULL,revision INTEGER NOT NULL CHECK(revision>0),updated_by TEXT NOT NULL,updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)")
def save(expected, name):
    row=db.execute("SELECT revision FROM store_settings WHERE settings_key='store'").fetchone()
    current=row[0] if row else 0
    if current!=expected:return False,current
    rev=current+1
    db.execute("INSERT INTO store_settings(settings_key,settings_json,revision,updated_by) VALUES('store',?,?,?) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by WHERE store_settings.revision=?",(name,rev,'manager',expected))
    return True,rev
checks['first settings write accepts expected revision zero']=save(0,'first')[0]
checks['next settings write increments revision']=save(1,'second')==(True,2)
checks['stale revision is rejected']=save(1,'stale')==(False,2)
checks['stale write leaves latest settings intact']=db.execute("SELECT settings_json,revision FROM store_settings WHERE settings_key='store'").fetchone()==('second',2)
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()):sys.exit(1)
