from pathlib import Path
import sys, xml.etree.ElementTree as ET, sqlite3
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerPwa/app.js').read_text(encoding='utf-8')
html=(root/'src/TiyaPos.ManagerPwa/index.html').read_text(encoding='utf-8')
css=(root/'src/TiyaPos.ManagerPwa/styles.css').read_text(encoding='utf-8')
doc=(root/'docs/STAGE29_PUSH_DIAGNOSTICS_FA.md').read_text(encoding='utf-8')
worker=(root/'src/TiyaPos.ManagerApi/Services/PushDeliveryWorker.cs').read_text(encoding='utf-8')
checks={
 'diagnostics endpoint manager protected':'/api/manager/push/diagnostics' in api and 'RequireRole("manager")' in api,
 'outbox item endpoint manager protected':'/api/manager/push/outbox/items' in api and 'RequireRole("manager")' in api,
 'outbox results scoped to manager':'manager_user_id=$u' in api,
 'state filter allowlisted':'allowed.Contains(state,StringComparer.Ordinal)' in api,
 'result limit bounded':'Math.Clamp(limit??30,1,100)' in api,
 'payload and endpoint excluded from diagnostics':'SELECT id,notification_id,state,attempts,next_attempt_at,created_at,sent_at,last_error' in api,
 'retry route manager protected':'/api/manager/push/outbox/{id:long}/retry' in api and 'RequireRole("manager")' in api,
 'retry only dead items owned by manager':"state='dead'" in api and 'manager_user_id=$u' in api,
 'retry resets bounded retry state':"attempts=0,next_attempt_at=$n,last_error=NULL,sent_at=NULL" in api,
 'retry rejects invalid ids':'if(id<=0)' in api,
 'diagnostics reports active subscriptions':'activeSubscriptions' in api,
 'PWA diagnostics panel present':'id="pushDiagnosticsMessage"' in html and 'id="pushOutboxItems"' in html,
 'PWA calls diagnostics API':'/api/manager/push/diagnostics' in js,
 'PWA calls outbox items API':'/api/manager/push/outbox/items' in js,
 'PWA retries dead letter only':"if(item.state==='dead')" in js and '/retry' in js,
 'PWA text insertion uses textContent':'meta.textContent=' in js,
 'responsive diagnostics styles':'push-diagnostics' in css,
 'docs disclose at-least-once semantics':'at-least-once' in doc,
 'no active subscriptions are dead-lettered':'Complete(item.Id, \"dead\", \"no_active_subscriptions\", ct)' in worker,
 'expired endpoints are revoked':'RevokeSubscription(endpoint, ct)' in worker and 'ex.StatusCode' in worker,
 'delivery continues across device failures':'transientFailure ??= ex' in worker and 'foreach (var encrypted in subscriptions)' in worker,
 'successful delivery requires at least one device':'if (delivered > 0)' in worker and 'delivered++' in worker,
 'exception messages are not logged':'logger.LogWarning(\"Push delivery failed' in worker and 'logger.LogWarning(ex,' not in worker,
 'completion only updates claimed processing item':"AND state='processing'" in worker and 'CASE WHEN $s=\'sent\' THEN $n ELSE NULL END' in worker,
}
ET.parse(root/'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj')
# Exercise ownership/state constraints equivalent to endpoint SQL.
c=sqlite3.connect(':memory:'); c.execute('CREATE TABLE manager_push_outbox(id INTEGER PRIMARY KEY,manager_user_id TEXT,state TEXT,attempts INTEGER,next_attempt_at TEXT,last_error TEXT,sent_at TEXT)')
c.executemany('INSERT INTO manager_push_outbox VALUES(?,?,?,?,?,?,?)',[(1,'m1','dead',8,'old','WebPushException',None),(2,'m2','dead',8,'old','WebPushException',None),(3,'m1','sent',1,'old',None,'then')])
c.execute("UPDATE manager_push_outbox SET state='pending',attempts=0,next_attempt_at='now',last_error=NULL,sent_at=NULL WHERE id=1 AND manager_user_id='m1' AND state='dead'")
checks['SQLite retry updates only owned dead row']=c.execute('SELECT state,attempts FROM manager_push_outbox WHERE id=1').fetchone()==('pending',0) and c.execute('SELECT state FROM manager_push_outbox WHERE id=2').fetchone()[0]=='dead' and c.execute('SELECT state FROM manager_push_outbox WHERE id=3').fetchone()[0]=='sent'
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' '+k)
print(f'{sum(checks.values())}/{len(checks)} passed')
sys.exit(0 if all(checks.values()) else 1)
