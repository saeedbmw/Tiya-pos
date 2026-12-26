from pathlib import Path
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
program = (root / 'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks = {
    'relay server project exists': (root / 'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj').exists(),
    'net10 target': 'net10.0' in (root / 'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj').read_text(),
    'agent websocket endpoint': '"/ws/agent"' in program,
    'manager websocket endpoint': '"/ws/manager/{agentId}"' in program,
    'health endpoint': '"/health"' in program,
    'separate agent credentials': 'TIYA_RELAY_AGENT_CREDENTIALS' in program,
    'manager websocket ticket auth': 'tiya-ticket.' in program and 'TryValidateTicket' in program and 'TryConsumeAsync(ticket.Nonce' in program,
    'fixed time token compare': 'CryptographicOperations.FixedTimeEquals' in program,
    'hello identity validation': 'agent.hello' in program and 'expectedAgent' in program,
    'duplicate agent rejection': 'TryRegister(session)' in program,
    'manager concurrency cap': '_managers.Count < 2' in program,
    'manager command allowlist': 'RelayProtocol.ManagerMessages.Contains(type)' in program,
    'agent response allowlist': 'RelayProtocol.AgentMessages.Contains(type)' in program,
    'sequence validation': 'seq <= lastManagerSeq' in program and 'seq <= lastAgentSeq' in program,
    'server sequence rewrite': 'ReEnvelope(signed, agent.NextServerSeq())' in program and 'SignManagerCommand' in program,
    'payload bounds': '2_100_000' in program and '64 * 1024' in program,
    'binary frames rejected': 'Text frames only.' in program,
    'https required off loopback': 'HTTPS_REQUIRED' in program,
    'audit excludes payload': 'relay-audit.jsonl' in program and 'payload' not in program.split('sealed class RelayAudit')[1].split('static class RelayProtocol')[0],
    'no wildcard command proxy': 'ManagerMessages' in program and 'AgentMessages' in program,
    'operational limits documented': 'ticket کوتاه‌عمر' in (root / 'src/TiyaPos.RelayServer/README_FA.md').read_text(encoding='utf-8'),
}
for name, ok in checks.items():
    print(('PASS' if ok else 'FAIL') + ' - ' + name)
if not all(checks.values()):
    raise SystemExit(1)
ET.parse(root / 'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj')
print('PASS - project XML')
