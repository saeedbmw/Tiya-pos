from pathlib import Path
import re, json, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
program=(root/'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
power=(root/'src/TiyaPos.RelayAgent/Services/PowerManagementService.cs').read_text(encoding='utf-8')
checks={
 'power service is opt-in': 'RemotePowerEnabled ? new PowerManagementService' in program,
 'separate 32-byte power secret': 'TIYA_REMOTE_POWER_SECRET' in program and 'exactly 64 hexadecimal' in program,
 'signed power request handler': 'case "power.request"' in program and 'powerManagement.Request' in program,
 'signed cancellation handler': 'case "power.cancel"' in program and 'powerManagement.Cancel' in program,
 'HMAC fixed-time comparison': 'CryptographicOperations.FixedTimeEquals' in power,
 'only shutdown/restart allowlisted': 'action is not ("shutdown" or "restart")' in power,
 'minimum delay enforced': 'delaySeconds is < 60 or > 900' in power,
 'request replay and rate controls': '_seen.Contains(requestId)' in power and 'TimeSpan.FromMinutes(2)' in power,
 'audit log persisted': 'remote-power.jsonl' in power,
 'system shutdown binary path pinned': 'Environment.SystemDirectory, "shutdown.exe"' in power,
 'WOL and deployment caveats documented': 'فرستنده همیشه‌روشن' in (root/'docs/STAGE23_POWER_MANAGEMENT_FA.md').read_text(encoding='utf-8'),
 'autostart tasks script exists': (root/'scripts/Install-TIYA-Autostart.ps1').exists(),
}
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' '+k)
if not all(checks.values()): raise SystemExit(1)
# balanced delimiter sanity (lexical rough check after stripping strings/comments is intentionally not a compiler)
for f in [root/'src/TiyaPos.RelayAgent/Program.cs', root/'src/TiyaPos.RelayAgent/Services/PowerManagementService.cs']:
    t=f.read_text(encoding='utf-8')
    assert t.count('{')==t.count('}'), f'Unbalanced braces: {f}'
print(f'PASS total {len(checks)} static checks')
