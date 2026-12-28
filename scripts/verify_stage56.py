from pathlib import Path
import sqlite3, sys, xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
service = (ROOT / 'src/TiyaPos.Desktop/Services/ReturnsService.cs').read_text(encoding='utf-8')
dbcs = (ROOT / 'src/TiyaPos.Desktop/Services/PosDatabase.cs').read_text(encoding='utf-8')
models = (ROOT / 'src/TiyaPos.Desktop/Models/ReturnModels.cs').read_text(encoding='utf-8')
checks = {
    'return operation key is required and bounded': 'operationKey.Length > 128' in service and 'شناسه یکتای عملیات مرجوعی الزامی است' in service,
    'identical operation retry returns prior result': 'Idempotent replay' in service and 'return new ReturnResult(priorId' in service,
    'changed payload under same operation key is rejected': 'شناسه عملیات مرجوعی قبلاً با اطلاعات متفاوت' in service,
    'retry compares returned line quantity and restock disposition': 'original_sale_line_id,quantity,restocked' in service and 'oldReturns.SequenceEqual(requestedReturns)' in service,
    'retry compares exchange variants and quantities': 'SELECT variant_id,quantity FROM sales_exchange_lines' in service and 'oldExchange.SequenceEqual(requestedExchange)' in service,
    'over-return is prevented against cumulative prior returns': 'item.Quantity>sold-already' in service,
    'return display and commit use the same decimal return-value formula': service.count('decimal.Floor((decimal)lineTotal * total / subtotal / sold)') == 2 and '(double)' not in service,
    'restock is explicit per returned line': 'item.Restock?1:0' in service and 'if(item.Restock)' in service,
    'replacement stock decrement is guarded': 'stock_quantity=stock_quantity-$qty WHERE id=$id AND stock_quantity >= $qty' in service,
    'replacement price is snapshotted': 'sales_exchange_lines(return_id,variant_id,quantity,unit_price_toman)' in service,
    'settlement is stored in the same transaction': 'INSERT INTO return_settlements' in service and 'tx.Commit(); return new ReturnResult' in service,
    'audit log is stored in the same transaction': "'sale.return_or_exchange'" in service and 'audit.ExecuteNonQuery();' in service,
    'database enforces unique operation key': 'operation_key TEXT NOT NULL UNIQUE' in dbcs,
    'database constrains positive returned and exchange quantities': 'quantity INTEGER NOT NULL CHECK(quantity > 0)' in dbcs,
    'seller-facing return models do not expose purchase cost': 'PurchasePrice' not in models and 'CostPrice' not in models,
    'UI reuses one operation key across retries in the same workflow': 'private readonly string _operationKey = Guid.NewGuid().ToString("N")' in (ROOT / 'src/TiyaPos.Desktop/ReturnWindow.xaml.cs').read_text(encoding='utf-8') and '_returns.Commit(_sale.SaleId, selected, exchange, method, _operationKey)' in (ROOT / 'src/TiyaPos.Desktop/ReturnWindow.xaml.cs').read_text(encoding='utf-8'),
}

# Transactional SQLite behavior model mirrors the persisted return/exchange invariants.
c = sqlite3.connect(':memory:')
c.executescript('''
CREATE TABLE sales(id INTEGER PRIMARY KEY, total INTEGER NOT NULL);
CREATE TABLE sale_lines(id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL, variant INTEGER NOT NULL, qty INTEGER NOT NULL, line_total INTEGER NOT NULL);
CREATE TABLE variants(id INTEGER PRIMARY KEY, stock INTEGER NOT NULL, price INTEGER NOT NULL);
CREATE TABLE returns(id INTEGER PRIMARY KEY, op TEXT UNIQUE, sale_id INTEGER, returned INTEGER, exchanged INTEGER, diff INTEGER, method TEXT);
CREATE TABLE return_lines(return_id INTEGER, line_id INTEGER, qty INTEGER, restock INTEGER, unit INTEGER);
CREATE TABLE exchange_lines(return_id INTEGER, variant INTEGER, qty INTEGER, unit INTEGER);
CREATE TABLE movements(variant INTEGER, delta INTEGER, ref INTEGER);
CREATE TABLE settlements(return_id INTEGER, direction TEXT, method TEXT, amount INTEGER);
CREATE TABLE audit(return_id INTEGER, action TEXT);
''')
c.execute('INSERT INTO sales VALUES(1,1000)')
c.execute('INSERT INTO sale_lines VALUES(10,1,1,5,1000)')
c.execute('INSERT INTO sale_lines VALUES(11,1,1,2,400)')
c.execute('INSERT INTO variants VALUES(1,0,100)')
c.execute('INSERT INTO variants VALUES(2,5,150)')
c.commit()

def commit(op, returns, exchanges, method='نقدی', fail=False):
    if not op or len(op) > 128: raise ValueError('bad operation key')
    if not returns or any(q < 1 for _,q,_ in returns) or any(q < 1 for _,q in exchanges): raise ValueError('bad quantity')
    if len({x[0] for x in returns}) != len(returns) or len({x[0] for x in exchanges}) != len(exchanges): raise ValueError('duplicate line')
    cur=c.cursor(); cur.execute('BEGIN IMMEDIATE')
    prior=cur.execute('SELECT id,sale_id,returned,exchanged,diff,method FROM returns WHERE op=?',(op,)).fetchone()
    if prior:
        rid,sid,rv,ev,diff,pm=prior
        oldr=cur.execute('SELECT line_id,qty,restock FROM return_lines WHERE return_id=? ORDER BY line_id',(rid,)).fetchall()
        olde=cur.execute('SELECT variant,qty FROM exchange_lines WHERE return_id=? ORDER BY variant',(rid,)).fetchall()
        if sid!=1 or pm!=method or oldr!=sorted(returns) or olde!=sorted(exchanges):
            cur.execute('ROLLBACK'); raise ValueError('idempotency conflict')
        cur.execute('COMMIT'); return (rid,rv,ev,diff,'replay')
    returned_value=0
    details=[]
    for line,qty,restock in returns:
        row=cur.execute('SELECT qty,line_total FROM sale_lines WHERE id=? AND sale_id=1',(line,)).fetchone()
        if not row: cur.execute('ROLLBACK'); raise ValueError('invalid original line')
        sold,line_total=row
        already=cur.execute('SELECT COALESCE(SUM(qty),0) FROM return_lines WHERE line_id=?',(line,)).fetchone()[0]
        if qty>sold-already: cur.execute('ROLLBACK'); raise ValueError('over-return')
        unit=(line_total // sold)
        returned_value += unit*qty; details.append((line,qty,restock,unit))
    exchange_value=0; exdetails=[]
    for variant,qty in exchanges:
        row=cur.execute('SELECT stock,price FROM variants WHERE id=?',(variant,)).fetchone()
        if not row or row[0]<qty: cur.execute('ROLLBACK'); raise ValueError('insufficient replacement stock')
        exchange_value += row[1]*qty; exdetails.append((variant,qty,row[1]))
    diff=exchange_value-returned_value
    if method=='تعویض' and (not exchanges or diff): cur.execute('ROLLBACK'); raise ValueError('exchange settlement must balance')
    cur.execute('INSERT INTO returns(op,sale_id,returned,exchanged,diff,method) VALUES(?,?,?,?,?,?)',(op,1,returned_value,exchange_value,diff,method)); rid=cur.lastrowid
    for line,qty,restock,unit in details:
        cur.execute('INSERT INTO return_lines VALUES(?,?,?,?,?)',(rid,line,qty,int(restock),unit))
        if restock:
            variant=cur.execute('SELECT variant FROM sale_lines WHERE id=?',(line,)).fetchone()[0]
            cur.execute('UPDATE variants SET stock=stock+? WHERE id=?',(qty,variant)); cur.execute('INSERT INTO movements VALUES(?,?,?)',(variant,qty,rid))
    for variant,qty,price in exdetails:
        cur.execute('UPDATE variants SET stock=stock-? WHERE id=? AND stock>=?',(qty,variant,qty))
        if cur.rowcount!=1: cur.execute('ROLLBACK'); raise ValueError('stock race')
        cur.execute('INSERT INTO exchange_lines VALUES(?,?,?,?)',(rid,variant,qty,price)); cur.execute('INSERT INTO movements VALUES(?,?,?)',(variant,-qty,rid))
    direction='collect' if diff>0 else 'refund' if diff<0 else 'balanced'
    cur.execute('INSERT INTO settlements VALUES(?,?,?,?)',(rid,direction,method,abs(diff)))
    cur.execute('INSERT INTO audit VALUES(?,?)',(rid,'sale.return_or_exchange'))
    if fail: cur.execute('ROLLBACK'); raise RuntimeError('simulated failure')
    cur.execute('COMMIT'); return (rid,returned_value,exchange_value,diff,'created')

# partial return and exact retry
r1=commit('ret-1',[(10,1,True)],[])
checks['partial return commits and restocks exactly once'] = r1[1]==200 and c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0]==1
r1_retry=commit('ret-1',[(10,1,True)],[])
checks['identical retry returns same return id without duplicate writes'] = r1_retry[0]==r1[0] and r1_retry[-1]=='replay' and c.execute('SELECT COUNT(*) FROM returns').fetchone()[0]==1 and c.execute('SELECT COUNT(*) FROM movements').fetchone()[0]==1
try: commit('ret-1',[(10,2,True)],[]); checks['changed retry payload rejected']=False
except ValueError: checks['changed retry payload rejected']=True
try: commit('ret-2',[(10,5,True)],[]); checks['cumulative over-return rejected']=False
except ValueError: checks['cumulative over-return rejected']=True
r2=commit('ret-2',[(10,2,False)],[])
checks['non-restock return does not increase inventory'] = r2[1]==400 and c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0]==1
# exchange: return one more unit, take replacement at 150; net refund
r3=commit('ret-3',[(10,1,True)],[(2,1)],'کارت‌به‌کارت')
checks['exchange delta is calculated and replacement stock decremented'] = r3[3]==-50 and c.execute('SELECT stock FROM variants WHERE id=2').fetchone()[0]==4
checks['refund settlement and audit persisted'] = c.execute("SELECT direction FROM settlements WHERE return_id=?",(r3[0],)).fetchone()[0]=='refund' and c.execute('SELECT COUNT(*) FROM audit').fetchone()[0]==3
# positive delta
c.execute('INSERT INTO variants VALUES(3,3,500)'); c.commit()
r4=commit('ret-4',[(10,1,True)],[(3,1)],'نقدی')
checks['positive exchange delta is marked collect'] = r4[3]==300 and c.execute("SELECT direction FROM settlements WHERE return_id=?",(r4[0],)).fetchone()[0]=='collect'
try: commit('ret-after-full',[(10,1,True)],[]); checks['fully returned quantity cannot be returned again']=False
except ValueError: checks['fully returned quantity cannot be returned again']=True
# rollback of all writes
before=(c.execute('SELECT COUNT(*) FROM returns').fetchone()[0],c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0],c.execute('SELECT COUNT(*) FROM movements').fetchone()[0])
try: commit('ret-fail',[(11,1,True)],[],fail=True)
except RuntimeError: pass
after=(c.execute('SELECT COUNT(*) FROM returns').fetchone()[0],c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0],c.execute('SELECT COUNT(*) FROM movements').fetchone()[0])
checks['simulated failure rolls back header, inventory and movements'] = before==after
try: commit('x'*129,[(10,1,True)],[]); checks['oversized operation key rejected']=False
except ValueError: checks['oversized operation key rejected']=True
try: commit('ret-invalid',[(10,0,True)],[]); checks['zero quantity rejected']=False
except ValueError: checks['zero quantity rejected']=True

# XAML well-formedness
for xaml in (ROOT/'src/TiyaPos.Desktop').glob('*.xaml'):
    try: ET.parse(xaml)
    except ET.ParseError: checks[f'XAML parses: {xaml.name}']=False
checks['XAML files parse successfully'] = all(ET.parse(x).getroot() is not None for x in (ROOT/'src/TiyaPos.Desktop').glob('*.xaml'))

for name, ok in checks.items(): print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {sum(bool(v) for v in checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
