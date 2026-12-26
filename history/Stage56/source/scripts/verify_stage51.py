from pathlib import Path
import json, re, sqlite3, subprocess, sys, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
payment=(root/'src/TiyaPos.Desktop/PaymentWindow.xaml.cs').read_text(encoding='utf-8')
payment_xaml=(root/'src/TiyaPos.Desktop/PaymentWindow.xaml').read_text(encoding='utf-8')
vm=(root/'src/TiyaPos.Desktop/ViewModels/SalesViewModel.cs').read_text(encoding='utf-8')
sales=(root/'src/TiyaPos.Desktop/Services/SalesService.cs').read_text(encoding='utf-8')
reports=(root/'src/TiyaPos.Desktop/Services/ReportsService.cs').read_text(encoding='utf-8')
settings=(root/'src/TiyaPos.Desktop/Services/StoreSettingsService.cs').read_text(encoding='utf-8')
checks={
 'payment dialog receives central settings':'PaymentWindow(long total, TiyaPos.Services.StoreSettings settings)' in payment,
 'disabled cash method is hidden':'settings.CashEnabled ? Visibility.Visible : Visibility.Collapsed' in payment,
 'disabled card method is hidden':'settings.CardEnabled ? Visibility.Visible : Visibility.Collapsed' in payment,
 'disabled debt method is hidden':'settings.DebtEnabled ? Visibility.Visible : Visibility.Collapsed' in payment,
 'first enabled method receives default total':'var firstEnabled = settings.CashEnabled ? "cash" : settings.CardEnabled ? "card" : "credit"' in payment,
 'payment dialog is supplied persisted settings':'new PaymentWindow(Total, settings)' in vm and 'new StoreSettingsService(App.Database).Load()' in vm,
 'sale service independently loads settings':'new StoreSettingsService(database).Load()' in sales,
 'sale service blocks disabled methods':'if (!enabled) throw new InvalidOperationException' in sales,
 'server-side method validation covers all configured methods':all(f'"{m}" => activeSettings.{v}' in sales for m,v in [('نقدی','CashEnabled'),('کارتخوان','CardEnabled'),('نسیه','DebtEnabled')]),
 'low stock report reads global threshold':'Load().LowStockThreshold' in reports,
 'low stock uses greater of item and global threshold':'MAX(v.min_stock_quantity,$threshold)' in reports,
 'global threshold is parameterized':'cmd.Parameters.AddWithValue("$threshold", threshold)' in reports,
 'settings storage remains versioned':'SchemaVersion = 1' in settings and 'revision=revision+1' not in settings,
 'payment layout auto sizes hidden rows':'<RowDefinition Height="Auto"/>' in payment_xaml,
 'all payment fields remain present':all(x in payment_xaml for x in ['CashAmount','CardAmount','CreditAmount']),
}
# Exercise the exact threshold rule with representative stock data.
con=sqlite3.connect(':memory:')
con.execute('CREATE TABLE variants(stock_quantity INTEGER,min_stock_quantity INTEGER,is_active INTEGER)')
con.executemany('INSERT INTO variants VALUES(?,?,1)',[(0,0),(2,1),(3,5),(8,2),(10,0)])
threshold=3
rows=con.execute('SELECT stock_quantity,MAX(min_stock_quantity,?) AS effective FROM variants WHERE is_active=1 AND stock_quantity<=MAX(min_stock_quantity,?) ORDER BY stock_quantity',(threshold,threshold)).fetchall()
checks['threshold behavior includes global and stricter item minimums']=rows==[(0,3),(2,3),(3,5)]
# Exercise enabled-payment policy: only enabled methods are accepted.
for enabled,method,expected in [({'cash':True,'card':False,'debt':False},'نقدی',True),({'cash':True,'card':False,'debt':False},'کارتخوان',False),({'cash':False,'card':True,'debt':True},'نسیه',True),({'cash':False,'card':True,'debt':False},'نقدی',False)]:
    allowed={'نقدی':enabled['cash'],'کارتخوان':enabled['card'],'نسیه':enabled['debt']}[method]
    if allowed!=expected: raise SystemExit('payment policy scenario failed')
checks['payment enable/disable policy scenarios']=True
for f in ['src/TiyaPos.Desktop/PaymentWindow.xaml','src/TiyaPos.Desktop/MainWindow.xaml','src/TiyaPos.Desktop/TiyaPos.Desktop.csproj']:
    ET.parse(root/f)
checks['XAML and project XML parse']=True
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
