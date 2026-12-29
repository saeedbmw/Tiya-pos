from pathlib import Path
import sqlite3, xml.etree.ElementTree as ET
r=Path(__file__).resolve().parents[1]; d=r/'src/TiyaPos.Desktop'; cache=(d/'Services/RecoveryCacheService.cs').read_text(); ui=(d/'CustomerWindow.xaml.cs').read_text(); svc=(d/'Services/CustomerService.cs').read_text(); checks=[]
def check(n,v):
 checks.append(bool(v)); print(('PASS' if v else 'FAIL')+' - '+n)
check('all financial flows reserve',ui.count('TryReserve(')==3)
check('all financial flows clear conditionally',ui.count('ClearIfMatches(')==3 and '_recovery.Clear(cacheKey)' not in ui)
check('service compares full replay payload',all(x in svc for x in ['r.GetInt64(0)!=customerId','r.GetString(1)!=type','r.GetInt64(2)!=amountToman','r.GetString(3)!=method','r.GetString(4)!=note','r.GetString(5)!=actor.Username']))
check('transaction commits after audit',svc.index('InsertAudit(db,tx')<svc.rindex('tx.Commit()'))
check('both XAML documents parse',all(ET.parse(d/n) is not None for n in ['CustomerWindow.xaml','AmountEntryWindow.xaml']))
import re
sql=re.search(r'cmd.CommandText = "(DELETE FROM recovery_cache WHERE cache_key=\$k AND operation_type=\$t AND payload_json=\$p)"',cache).group(1)
db=sqlite3.connect(':memory:'); db.execute('CREATE TABLE recovery_cache(cache_key TEXT PRIMARY KEY,operation_type TEXT,payload_json TEXT)'); db.execute('INSERT INTO recovery_cache VALUES(?,?,?)',('slot','payment','old'))
check('stale payload cannot delete newer row',db.execute(sql,{'k':'slot','t':'payment','p':'stale'}).rowcount==0)
check('wrong type cannot delete',db.execute(sql,{'k':'slot','t':'deposit','p':'old'}).rowcount==0)
check('exact snapshot deletes once',db.execute(sql,{'k':'slot','t':'payment','p':'old'}).rowcount==1 and db.execute(sql,{'k':'slot','t':'payment','p':'old'}).rowcount==0)
print(f'RESULT: {sum(checks)}/{len(checks)} passed'); raise SystemExit(not all(checks))
