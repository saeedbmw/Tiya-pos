from pathlib import Path
import sqlite3, sys, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
service = (ROOT / 'src/TiyaPos.Desktop/Services/InventoryService.cs').read_text(encoding='utf-8')
window = (ROOT / 'src/TiyaPos.Desktop/InventoryWindow.xaml.cs').read_text(encoding='utf-8')
dbcs = (ROOT / 'src/TiyaPos.Desktop/Services/PosDatabase.cs').read_text(encoding='utf-8')
checks = {
    'purchase operation key is required and bounded': 'normalizedOperationKey.Length > 128' in service and 'شناسه یکتای رسید خرید الزامی است' in service,
    'operation key is normalized before lookup and insert': service.count('AddWithValue("$k", normalizedOperationKey)') == 2,
    'identical retry compares complete header payload': all(x in service for x in ['priorSupplier != supplierId', 'priorInvoice != normalizedInvoice', 'priorTotal != total', 'priorNote != normalizedNote']),
    'identical retry compares sorted purchase lines': 'priorLines.SequenceEqual(requestedLines)' in service and 'OrderBy(x => x.VariantId)' in service,
    'changed payload under reused key is rejected': 'شناسه عملیات قبلاً برای رسیدی با اطلاعات متفاوت' in service,
    'line quantity and unit cost are validated': 'x.VariantId <= 0 || x.Quantity < 1 || x.UnitCostToman < 0' in service,
    'duplicate variants in one receipt are rejected': 'GroupBy(x => x.VariantId).Any(g => g.Count() > 1)' in service,
    'purchase totals use checked integer arithmetic': 'checked(total + checked((long)line.Quantity * line.UnitCostToman))' in service,
    'supplier must be active before new receipt': 'SELECT 1 FROM suppliers WHERE id=$s AND is_active=1' in service,
    'all variants validated before header insert': service.index('Validate every variant') < service.index('INSERT INTO purchase_receipts'),
    'stock increase is bounded and checked for one row': 'stock_quantity <= 2147483647-$q' in service and 'stock.ExecuteNonQuery() != 1' in service,
    'purchase lines, stock and movements share transaction': all(x in service for x in ['item.Transaction = tx', 'stock.Transaction = tx', 'move.Transaction = tx', 'tx.Commit();\n        return receiptId;']),
    'supplier ledger avoids zero-value rows': 'supplierId is long supplierIdValue && total > 0' in service,
    'audit log is part of purchase transaction': "'purchase_received','purchase_receipt'" in service and 'audit.Transaction = tx' in service,
    'database enforces unique purchase operation key': 'operation_key TEXT NOT NULL UNIQUE' in dbcs,
    'barcode is unique at database level': 'barcode TEXT NOT NULL UNIQUE' in dbcs,
    'purchase UI preserves operation key through recovery': 'PurchaseOperationKey' in window and '_purchaseOperationKey=string.IsNullOrWhiteSpace(draft.PurchaseOperationKey)' in window,
    'purchase UI rotates key only after successful receipt': '_purchaseOperationKey=Guid.NewGuid().ToString("N")' in window and 'ClearRecovery(); _purchaseOperationKey' in window,
}

# Transactional SQLite model exercises the purchase invariants and failure paths.
c = sqlite3.connect(':memory:')
c.execute('PRAGMA foreign_keys=ON')
c.executescript('''
CREATE TABLE suppliers(id INTEGER PRIMARY KEY, active INTEGER NOT NULL);
CREATE TABLE variants(id INTEGER PRIMARY KEY, active INTEGER NOT NULL, stock INTEGER NOT NULL CHECK(stock>=0 AND stock<=2147483647), cost INTEGER);
CREATE TABLE receipts(id INTEGER PRIMARY KEY, op TEXT UNIQUE, supplier INTEGER REFERENCES suppliers(id), invoice TEXT, total INTEGER, note TEXT);
CREATE TABLE lines(id INTEGER PRIMARY KEY, receipt INTEGER REFERENCES receipts(id), variant INTEGER REFERENCES variants(id), qty INTEGER CHECK(qty>0), cost INTEGER CHECK(cost>=0), total INTEGER);
CREATE TABLE movements(variant INTEGER, qty INTEGER, receipt INTEGER);
CREATE TABLE ledger(supplier INTEGER, receipt INTEGER, amount INTEGER CHECK(amount>0));
CREATE TABLE audit(receipt INTEGER, action TEXT);
INSERT INTO suppliers VALUES(1,1),(2,0);
INSERT INTO variants VALUES(10,1,5,100),(11,1,0,200),(12,1,2147483647,0);
''')

def receive(op, supplier, invoice, lines, note=''):
    if not op or len(op.strip()) > 128: raise ValueError('bad operation key')
    if not lines or any(v<=0 or q<=0 or cost<0 for v,q,cost in lines): raise ValueError('bad line')
    if len({v for v,_,_ in lines}) != len(lines): raise ValueError('duplicate variant')
    lines=sorted(lines)
    total=sum(q*cost for _,q,cost in lines)
    if total > 2**63-1: raise OverflowError('total overflow')
    cur=c.cursor(); cur.execute('BEGIN IMMEDIATE')
    old=cur.execute('SELECT id,supplier,invoice,total,note FROM receipts WHERE op=?',(op.strip(),)).fetchone()
    if old:
        old_lines=cur.execute('SELECT variant,qty,cost FROM lines WHERE receipt=? ORDER BY variant',(old[0],)).fetchall()
        if old[1:] != (supplier,invoice,total,note) or old_lines != lines:
            cur.execute('ROLLBACK'); raise ValueError('idempotency conflict')
        cur.execute('COMMIT'); return old[0], 'replay'
    if supplier is not None and cur.execute('SELECT 1 FROM suppliers WHERE id=? AND active=1',(supplier,)).fetchone() is None:
        cur.execute('ROLLBACK'); raise ValueError('inactive supplier')
    for variant,qty,cost in lines:
        row=cur.execute('SELECT active,stock FROM variants WHERE id=?',(variant,)).fetchone()
        if not row or row[0] != 1 or row[1] > 2147483647-qty:
            cur.execute('ROLLBACK'); raise ValueError('invalid variant or stock overflow')
    cur.execute('INSERT INTO receipts(op,supplier,invoice,total,note) VALUES(?,?,?,?,?)',(op.strip(),supplier,invoice,total,note))
    rid=cur.lastrowid
    for variant,qty,cost in lines:
        cur.execute('INSERT INTO lines(receipt,variant,qty,cost,total) VALUES(?,?,?,?,?)',(rid,variant,qty,cost,qty*cost))
        cur.execute('UPDATE variants SET stock=stock+?,cost=? WHERE id=? AND active=1 AND stock<=2147483647-?',(qty,cost,variant,qty))
        if cur.rowcount != 1: cur.execute('ROLLBACK'); raise ValueError('stock update race')
        cur.execute('INSERT INTO movements VALUES(?,?,?)',(variant,qty,rid))
    if supplier is not None and total>0: cur.execute('INSERT INTO ledger VALUES(?,?,?)',(supplier,rid,total))
    cur.execute('INSERT INTO audit VALUES(?,?)',(rid,'purchase_received'))
    cur.execute('COMMIT'); return rid,'created'

rid,status=receive(' purchase-1 ',1,'INV-1',[(10,2,120),(11,3,200)],'batch')
checks['multi-line receipt commits total, stock, movements, ledger and audit'] = status=='created' and c.execute('SELECT total FROM receipts WHERE id=?',(rid,)).fetchone()[0]==840 and c.execute('SELECT stock FROM variants WHERE id=10').fetchone()[0]==7 and c.execute('SELECT stock FROM variants WHERE id=11').fetchone()[0]==3 and c.execute('SELECT COUNT(*) FROM movements WHERE receipt=?',(rid,)).fetchone()[0]==2 and c.execute('SELECT amount FROM ledger WHERE receipt=?',(rid,)).fetchone()[0]==840 and c.execute('SELECT COUNT(*) FROM audit WHERE receipt=?',(rid,)).fetchone()[0]==1
rid2,status2=receive('purchase-1',1,'INV-1',[(11,3,200),(10,2,120)],'batch')
checks['identical retry returns same receipt without duplicate writes'] = rid2==rid and status2=='replay' and c.execute('SELECT COUNT(*) FROM receipts').fetchone()[0]==1 and c.execute('SELECT COUNT(*) FROM movements').fetchone()[0]==2
for name,args in [
    ('changed supplier rejected',('purchase-1',None,'INV-1',[(10,2,120),(11,3,200)],'batch')),
    ('changed invoice rejected',('purchase-1',1,'INV-CHANGED',[(10,2,120),(11,3,200)],'batch')),
    ('changed quantity rejected',('purchase-1',1,'INV-1',[(10,1,120),(11,3,200)],'batch')),
    ('changed note rejected',('purchase-1',1,'INV-1',[(10,2,120),(11,3,200)],'other')),
    ('duplicate variant rejected',('purchase-2',1,'INV-2',[(10,1,100),(10,2,100)],'')),
    ('inactive supplier rejected',('purchase-3',2,'INV-3',[(10,1,100)],'')),
    ('inactive/missing variant rejected',('purchase-4',1,'INV-4',[(999,1,100)],'')),
    ('stock overflow rejected',('purchase-5',1,'INV-5',[(12,1,0)],'')),
]:
    before=(c.execute('SELECT COUNT(*) FROM receipts').fetchone()[0],c.execute('SELECT COUNT(*) FROM movements').fetchone()[0])
    try: receive(*args); checks[name]=False
    except (ValueError, OverflowError): checks[name]=True
    after=(c.execute('SELECT COUNT(*) FROM receipts').fetchone()[0],c.execute('SELECT COUNT(*) FROM movements').fetchone()[0])
    checks[name] = checks[name] and before==after
# Zero-cost supplier receipt should be valid without violating positive ledger amount constraint.
r0,s0=receive('purchase-free',1,'FREE-1',[(11,1,0)],'free sample')
checks['zero-total supplier receipt skips zero-value ledger row'] = s0=='created' and c.execute('SELECT COUNT(*) FROM ledger WHERE receipt=?',(r0,)).fetchone()[0]==0
# SQLite integer overflow must fail without leaving a partial header.
try:
    receive('purchase-overflow',1,'BIG',[(10,2147483647,2**63-1)],'')
    checks['total overflow rejected before write']=False
except OverflowError:
    checks['total overflow rejected before write']=c.execute("SELECT COUNT(*) FROM receipts WHERE op='purchase-overflow'").fetchone()[0]==0

for x in (ROOT/'src/TiyaPos.Desktop').glob('*.xaml'):
    try: ET.parse(x)
    except ET.ParseError: checks[f'XAML parses: {x.name}']=False
checks['all desktop XAML files parse'] = all(ET.parse(x).getroot() is not None for x in (ROOT/'src/TiyaPos.Desktop').glob('*.xaml'))

for name, ok in checks.items(): print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {sum(bool(v) for v in checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
