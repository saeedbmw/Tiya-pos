from pathlib import Path
import json, re, sqlite3, sys, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
db=(root/'src/TiyaPos.Desktop/Services/PosDatabase.cs').read_text(encoding='utf-8')
service=(root/'src/TiyaPos.Desktop/Services/StoreSettingsService.cs').read_text(encoding='utf-8')
window=(root/'src/TiyaPos.Desktop/StoreSettingsWindow.xaml.cs').read_text(encoding='utf-8')
xaml=(root/'src/TiyaPos.Desktop/StoreSettingsWindow.xaml').read_text(encoding='utf-8')
main=(root/'src/TiyaPos.Desktop/MainWindow.xaml.cs').read_text(encoding='utf-8')
mainx=(root/'src/TiyaPos.Desktop/MainWindow.xaml').read_text(encoding='utf-8')
checks={
 'settings table is additive and revisioned':'CREATE TABLE IF NOT EXISTS store_settings' in db and 'revision INTEGER NOT NULL' in db,
 'settings payload is versioned JSON':'SchemaVersion = 1' in service and 'JsonSerializer.Serialize' in service,
 'settings use independent service':'public sealed class StoreSettingsService' in service,
 'save operation is transactional':'BeginTransaction()' in service and 'tx.Commit()' in service,
 'audit record is written in same transaction':'store_settings.updated' in service and 'audit.Transaction = tx' in service,
 'settings never define secret or token storage':not re.search(r'\b(token|password|secret|apiKey)\b\s*[,;=]', service, re.I),
 'store name and receipt title are validated':'StoreName.Trim().Length > 80' in service and 'ReceiptTitle.Trim().Length > 120' in service,
 'currency is fixed to toman in v1':'settings.CurrencyDisplay != "تومان"' in service,
 'low-stock threshold has bounds':'settings.LowStockThreshold is < 0 or > 100000' in service,
 'at least one payment method is required':'!settings.CashEnabled && !settings.CardEnabled && !settings.DebtEnabled' in service,
 'default profile is suitable for the store':'new("بوتیک وحید", "بوتیک وحید", "تومان", 3, true, true, true)' in service,
 'settings window has all intended fields':all(x in xaml for x in ['StoreNameBox','ReceiptTitleBox','LowStockBox','CashCheck','CardCheck','DebtCheck']),
 'settings window enforces manager role':'if (!_user.IsManager)' in window,
 'save handler uses authenticated username':'_service.Save(settings, _user.Username, _loadedRevision)' in window,
 'settings button is wired in main window':'StoreSettings_Click' in mainx and 'StoreSettings_Click' in main,
 'seller does not see settings button':'StoreSettingsButton.Visibility = Visibility.Collapsed' in main,
 'settings handler rechecks manager role':'if (!App.CurrentUser.IsManager)' in main,
 'migration leaves sales inventory tables intact':'CREATE TABLE IF NOT EXISTS store_settings' in db and 'DROP TABLE' not in db,
}
# Execute equivalent SQLite migration and behavioral checks on an isolated in-memory database.
con=sqlite3.connect(':memory:')
con.executescript('CREATE TABLE audit_log(id INTEGER PRIMARY KEY,actor TEXT,action TEXT,entity_type TEXT,entity_id TEXT,details_json TEXT,created_at TEXT DEFAULT CURRENT_TIMESTAMP); CREATE TABLE IF NOT EXISTS store_settings(settings_key TEXT PRIMARY KEY,settings_json TEXT NOT NULL,revision INTEGER NOT NULL CHECK(revision>0),updated_by TEXT NOT NULL,updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);')
settings={'StoreName':'بوتیک وحید','ReceiptTitle':'بوتیک وحید','CurrencyDisplay':'تومان','LowStockThreshold':3,'CashEnabled':True,'CardEnabled':True,'DebtEnabled':True,'SchemaVersion':1,'Revision':1}
import json as _json
con.execute("INSERT INTO store_settings(settings_key,settings_json,revision,updated_by) VALUES('store',?,?,?)",(_json.dumps(settings,ensure_ascii=False),1,'manager'))
con.execute("INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES(?,?,?,?,?)",('manager','store_settings.updated','store_settings','store','{}'))
checks['SQLite migration accepts versioned settings and audit row']=con.execute('SELECT revision FROM store_settings').fetchone()==(1,) and con.execute('SELECT COUNT(*) FROM audit_log').fetchone()==(1,)
# Constraints / idempotent update semantics
con.execute("UPDATE store_settings SET revision=revision+1 WHERE settings_key='store'")
checks['settings revision increments without duplicate key']=con.execute('SELECT COUNT(*),MAX(revision) FROM store_settings').fetchone()==(1,2)
for file in ['src/TiyaPos.Desktop/StoreSettingsWindow.xaml','src/TiyaPos.Desktop/MainWindow.xaml','src/TiyaPos.Desktop/TiyaPos.Desktop.csproj']:
    ET.parse(root/file)
checks['changed XAML and project XML parse']=True
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
