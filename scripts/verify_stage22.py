from pathlib import Path
import re, sys
root=Path(__file__).resolve().parents[1]
program=(root/'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
service=(root/'src/TiyaPos.RelayAgent/Services/RemoteInputService.cs').read_text(encoding='utf-8')
checks={
 'remote-control capability is opt-in': 'remoteInput is null ?' in program and 'remote-input' in program,
 'signed start and command envelopes': 'control.session.start' in program and 'control.input' in program and 'HMACSHA256.HashData' in service,
 'short session lease': 'now.AddMinutes(5)' in service,
 'command freshness and replay sequence': 'Math.Abs(now - sentAtUnix) > 30' in service and 'sequence <= _lastCommandSequence' in service,
 'bounded normalized mouse coordinates': 'x is < 0 or > 1' in service and 'y is < 0 or > 1' in service,
 'bounded wheel input': 'value is < -1200 or > 1200' in service,
 'restricted key allowlist': 'TryAllowedKey' in service and '0x5B' not in service and '0x5C' not in service and '0x11' not in service and '0x12' not in service,
 'audit log': 'remote-control.jsonl' in service and 'Audit("input"' in service,
 'stop on relay disconnect': 'remoteInput?.Stop("relay.disconnected")' in program,
 'control secret is not hardcoded': 'TIYA_REMOTE_CONTROL_SECRET' in program and 'TIYA_REMOTE_CONTROL_SECRET' in service,
 'no arbitrary process or shell launch': not re.search(r'Process\.Start|cmd\.exe|powershell\.exe', service, re.I),
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
sys.exit(0 if all(checks.values()) else 1)
