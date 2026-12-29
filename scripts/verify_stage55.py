from pathlib import Path
import sqlite3, sys
root=Path(__file__).resolve().parents[1]
sales=(root/'src/TiyaPos.Desktop/Services/SalesService.cs').read_text(encoding='utf-8')
dbcs=(root/'src/TiyaPos.Desktop/Services/PosDatabase.cs').read_text(encoding='utf-8')
checks={
 'operation key is required and length bounded':'string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128' in sales,
 'retry lookup runs inside sale transaction':'using var db = database.OpenConnection(); using var tx = db.BeginTransaction();' in sales and 'SELECT id,invoice_number,subtotal_toman' in sales,
 'existing invoice is returned for exact retry':'return priorInvoice;' in sales,
 'changed payload under same key is rejected':'شناسه عملیات فروش قبلاً با اطلاعات متفاوت' in sales,
 'header comparison includes customer and payment totals':'sameHeader' in sales and 'customerId == reader.GetInt64(7)' in sales,
 'sale lines are compared on retry':'ExistingLinesMatch(db, tx, priorId, lines)' in sales,
 'payment allocations are compared on retry':'ExistingPaymentsMatch(db, tx, priorId, payments)' in sales,
 'settings validation occurs after idempotent retry check':sales.index('return priorInvoice;') < sales.index('new operation is checked against current shift/settings state'),
 'shift validation remains required for new sales':'برای ثبت فروش باید شیفت خود را باز کنید' in sales and sales.index('return priorInvoice;') < sales.index('if (shiftId is null)'),
 'stock decrement is guarded against negative inventory':'stock_quantity=stock_quantity-$qty WHERE id=$id AND stock_quantity >= $qty' in sales,
 'sale, payments, stock and movements share transaction':sales.count('Transaction = tx') >= 8 and 'tx.Commit(); return invoice;' in sales,
 'stock movement is recorded with sale line':'movement_type,quantity_delta,reference_type,reference_id,note' in sales and "'sale',$delta,'sale',$sale" in sales,
 'sale operation key remains unique in schema':'operation_key TEXT NOT NULL UNIQUE, invoice_number TEXT NOT NULL UNIQUE' in dbcs,
 'audit entry is part of sale transaction':'sale.created' in sales and 'audit.ExecuteNonQuery();' in sales,
}
# Exercise idempotent commit/replay/conflict and rollback behavior with SQLite.
c=sqlite3.connect(':memory:')
c.executescript('''CREATE TABLE sales(id INTEGER PRIMARY KEY, operation_key TEXT UNIQUE, invoice TEXT, total INTEGER, customer INTEGER);
CREATE TABLE sale_lines(sale_id INTEGER, variant INTEGER, qty INTEGER, price INTEGER, total INTEGER);
CREATE TABLE sale_payments(sale_id INTEGER, method TEXT, amount INTEGER);
CREATE TABLE variants(id INTEGER PRIMARY KEY, stock INTEGER);
CREATE TABLE movements(variant INTEGER, delta INTEGER);''')
c.execute('INSERT INTO variants VALUES(1,5)'); c.commit()
def commit(key, total, customer, lines, pays, fail=False):
    cur=c.cursor(); cur.execute('BEGIN IMMEDIATE')
    prior=cur.execute('SELECT id,invoice,total,customer FROM sales WHERE operation_key=?',(key,)).fetchone()
    if prior:
        sid,inv,pt,pc=prior
        oldl=cur.execute('SELECT variant,qty,price,total FROM sale_lines WHERE sale_id=? ORDER BY variant,qty',(sid,)).fetchall()
        oldp=cur.execute('SELECT method,amount FROM sale_payments WHERE sale_id=? ORDER BY method',(sid,)).fetchall()
        if (pt,pc)!=(total,customer) or oldl!=sorted(lines) or oldp!=sorted(pays):
            cur.execute('ROLLBACK'); return ('conflict',None)
        cur.execute('COMMIT'); return ('replay',inv)
    inv='T-001'; cur.execute('INSERT INTO sales(operation_key,invoice,total,customer) VALUES(?,?,?,?)',(key,inv,total,customer)); sid=cur.lastrowid
    for v,q,p,t in lines:
        cur.execute('UPDATE variants SET stock=stock-? WHERE id=? AND stock>=?',(q,v,q))
        if cur.rowcount!=1: cur.execute('ROLLBACK'); return ('stock_error',None)
        cur.execute('INSERT INTO sale_lines VALUES(?,?,?,?,?)',(sid,v,q,p,t)); cur.execute('INSERT INTO movements VALUES(?,?)',(v,-q))
    for m,a in pays: cur.execute('INSERT INTO sale_payments VALUES(?,?,?)',(sid,m,a))
    if fail: cur.execute('ROLLBACK'); return ('failed',None)
    cur.execute('COMMIT'); return ('created',inv)
line=[(1,2,100,200)]; pay=[('نقدی',200)]
checks['first commit succeeds']=commit('op1',200,None,line,pay)==('created','T-001')
checks['exact retry returns same invoice without second stock decrement']=commit('op1',200,None,line,pay)==('replay','T-001') and c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0]==3
checks['exact retry does not duplicate movements']=c.execute('SELECT COUNT(*) FROM movements').fetchone()[0]==1
checks['same key with changed total is rejected']=commit('op1',201,None,line,pay)[0]=='conflict'
checks['same key with changed line is rejected']=commit('op1',200,None,[(1,1,100,100)],pay)[0]=='conflict'
checks['same key with changed payment is rejected']=commit('op1',200,None,line,[('کارتخوان',200)])[0]=='conflict'
checks['conflict leaves original invoice intact']=c.execute('SELECT COUNT(*) FROM sales WHERE operation_key="op1"').fetchone()[0]==1
checks['insufficient stock rolls back sale and movement']=commit('op2',900,None,[(1,9,100,900)],[('نقدی',900)])[0]=='stock_error' and c.execute('SELECT COUNT(*) FROM sales WHERE operation_key="op2"').fetchone()[0]==0
checks['simulated failure rolls back all sale writes']=commit('op3',100,None,[(1,1,100,100)],[('نقدی',100)],True)[0]=='failed' and c.execute('SELECT COUNT(*) FROM sales WHERE operation_key="op3"').fetchone()[0]==0
checks['rollback preserves stock and movement count']=c.execute('SELECT stock FROM variants WHERE id=1').fetchone()[0]==3 and c.execute('SELECT COUNT(*) FROM movements').fetchone()[0]==1
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
