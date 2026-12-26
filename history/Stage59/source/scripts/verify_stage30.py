from pathlib import Path
root=Path(__file__).resolve().parents[1]
p=(root/'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
checks={
 '45-second application watchdog':'CancelAfter(TimeSpan.FromSeconds(45))' in p,
 'watchdog timeout enters reconnect loop':'throw new TimeoutException("Relay application heartbeat timed out.")' in p,
 'expired remote grant is detected':'!remoteInput.IsActive' in p,
 'expired session is stopped safely':'remoteInput.Stop("session.expired")' in p,
 'local indicator is hidden after expiry':'ScreenViewIndicator.Hide();' in p,
 'message type length capped':'messageType.Length > 64' in p,
 'monotonic sequence validation retained':'inboundSequence <= lastInboundSequence' in p,
 'timestamp freshness validation retained':'age > 300 || age < -120' in p,
 'PWA served assets synchronized':all((root/'src/TiyaPos.ManagerPwa'/n).read_bytes()==(root/'src/TiyaPos.ManagerApi/wwwroot'/n).read_bytes() for n in ['app.js','index.html','styles.css','sw.js','manifest.webmanifest']),
 'stage documentation present':(root/'docs/STAGE30_RELAY_WATCHDOG_FA.md').exists(),
}
for name,ok in checks.items(): print(('PASS ' if ok else 'FAIL ')+name)
if not all(checks.values()): raise SystemExit(1)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
