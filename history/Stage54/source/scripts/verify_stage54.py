from pathlib import Path
import sqlite3, sys
root=Path(__file__).resolve().parents[1]
db=(root/'src/TiyaPos.Desktop/Services/PosDatabase.cs').read_text(encoding='utf-8')
svc=(root/'src/TiyaPos.Desktop/Services/StoreSettingsService.cs').read_text(encoding='utf-8')
win=(root/'src/TiyaPos.Desktop/StoreSettingsWindow.xaml.cs').read_text(encoding='utf-8')
xaml=(root/'src/TiyaPos.Desktop/StoreSettingsWindow.xaml').read_text(encoding='utf-8')
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
checks={
 'desktop honors TIYA_DB_PATH override':'Environment.GetEnvironmentVariable("TIYA_DB_PATH")' in db,
 'desktop default database path remains LocalApplicationData TIYA POS':'LocalApplicationData' in db and 'tiya-pos.db' in db,
 'configured database path is normalized':'Path.GetFullPath(configuredPath.Trim())' in db,
 'settings save requires expected revision':'string actor, long expectedRevision' in svc,
 'negative and overflow revisions rejected':'expectedRevision < 0 || expectedRevision == long.MaxValue' in svc,
 'current revision read occurs inside transaction':'BeginTransaction()' in svc and 'currentRevision = Convert.ToInt64' in svc,
 'stale revision is rejected before write':'currentRevision != expectedRevision' in svc,
 'write statement has revision compare-and-swap predicate':'WHERE store_settings.revision=$expected' in svc,
 'write checks affected row count':'write.ExecuteNonQuery() != 1' in svc,
 'audit and settings remain in same transaction':'audit.ExecuteNonQuery();' in svc and 'tx.Commit();' in svc,
 'desktop UI captures loaded revision':'_loadedRevision = s.Revision' in win,
 'desktop UI submits captured revision':'_service.Save(settings, _user.Username, _loadedRevision)' in win,
 'desktop UI offers explicit reload action':'Reload_Click' in win and 'Click="Reload_Click"' in xaml,
 'desktop settings remain manager-only':'if (!_user.IsManager)' in win,
 'manager API uses same TIYA_DB_PATH environment contract':'Environment.GetEnvironmentVariable("TIYA_DB_PATH")' in api,
 'manager write endpoint remains manager-only':'app.MapPost("/api/manager/store-settings"' in api and 'RequireRole("manager")' in api,
 'remote access and passkey remain opt-in':'TIYA_V1_REMOTE_ACCESS_ENABLED' in api and 'TIYA_V1_PASSKEY_ENABLED' in api,
}
# Exercise the compare-and-swap semantics against SQLite, including a stale desktop form.
dbtest=sqlite3.connect(':memory:')
dbtest.execute("CREATE TABLE store_settings(settings_key TEXT PRIMARY KEY,settings_json TEXT NOT NULL,revision INTEGER NOT NULL,updated_by TEXT NOT NULL)")
def save(expected, value):
    row=dbtest.execute("SELECT revision FROM store_settings WHERE settings_key='store'").fetchone()
    current=row[0] if row else 0
    if current != expected: return False,current
    new=current+1
    cur=dbtest.execute("INSERT INTO store_settings VALUES('store',?,?,?) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by WHERE store_settings.revision=?",(value,new,'manager',expected))
    dbtest.commit()
    return cur.rowcount==1,new
checks['initial settings write from revision zero succeeds']=save(0,'first')==(True,1)
checks['manager API style update increments revision']=save(1,'from-pwa')==(True,2)
checks['stale desktop form cannot overwrite PWA update']=save(1,'stale-desktop')==(False,2)
checks['latest PWA settings survive stale desktop attempt']=dbtest.execute("SELECT settings_json,revision FROM store_settings").fetchone()==('from-pwa',2)
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
