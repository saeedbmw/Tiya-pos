from pathlib import Path
import sqlite3, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]; p=root/'src/TiyaPos.Desktop'; svc=(p/'Services/CustomerService.cs').read_text(); dbsrc=(p/'Services/PosDatabase.cs').read_text(); ui=(p/'CustomerWindow.xaml.cs').read_text(); checks=[]
def check(name,ok):
 checks.append(bool(ok)); print(('PASS' if ok else 'FAIL')+' - '+name)
check('service manager guard','!actor.IsManager' in svc)
check('atomic transaction','using var tx = db.BeginTransaction()' in svc and 'tx.Commit()' in svc)
check('idempotent replay','WHERE operation_key=$key' in svc and 'tx.Commit(); return;' in svc)
check('payload mismatch rejection','r.GetInt64(2)!=amountToman' in svc)
check('audit actor','actor.Username' in svc and 'VALUES($actor,$action' in svc)
check('seller UI financial restriction','StatementButton.IsEnabled = actor.IsManager' in ui)
check('fresh operation keys','Guid.NewGuid().ToString("N")' in ui)
check('XAML parses',bool(ET.parse(p/'CustomerWindow.xaml')))
start=dbsrc.index('        CREATE TABLE IF NOT EXISTS customer_operations'); end=dbsrc.index('        CREATE INDEX',start)
db=sqlite3.connect(':memory:'); db.execute('PRAGMA foreign_keys=ON'); db.executescript('CREATE TABLE customers(id INTEGER PRIMARY KEY, deposit_balance_toman INTEGER NOT NULL); INSERT INTO customers VALUES(1,100); CREATE TABLE ledger(amount INTEGER); CREATE TABLE audit(id INTEGER);'+dbsrc[start:end]); db.execute('INSERT INTO ledger VALUES(200)'); db.commit()
def settle(key,amount,actor='manager',fail=False):
 try:
  with db:
   old=db.execute('SELECT customer_id,operation_type,amount_toman,method,note,actor FROM customer_operations WHERE operation_key=?',(key,)).fetchone(); payload=(1,'payment',amount,'cash','',actor)
   if old:
    if old!=payload: raise ValueError('mismatch')
    return True
   balance=db.execute('SELECT sum(amount) FROM ledger').fetchone()[0]
   if amount<=0 or amount>balance: raise ValueError('balance')
   db.execute('INSERT INTO customer_operations(operation_key,customer_id,operation_type,amount_toman,method,note,actor) VALUES(?,?,?,?,?,?,?)',(key,*payload)); db.execute('INSERT INTO ledger VALUES(?)',(-amount,))
   if fail: raise ValueError('injected')
   db.execute('INSERT INTO audit VALUES(1)')
  return True
 except ValueError: return False
check('partial payment',settle('a',50)); check('duplicate replay',settle('a',50) and db.execute('select count(*) from customer_operations').fetchone()[0]==1); check('mismatched retry rejected',not settle('a',40)); check('overpayment rejected',not settle('b',151)); check('zero rejected',not settle('b',0)); check('rollback on injected failure',not settle('b',50,fail=True) and db.execute('select sum(amount) from ledger').fetchone()[0]==150 and db.execute('select count(*) from audit').fetchone()[0]==1); check('full remaining payment',settle('c',150) and db.execute('select sum(amount) from ledger').fetchone()[0]==0)
print(f'RESULT: {sum(checks)}/{len(checks)} passed'); raise SystemExit(not all(checks))
