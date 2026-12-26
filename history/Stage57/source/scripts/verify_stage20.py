from pathlib import Path
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
agent = (root / 'src/TiyaPos.RelayAgent/Program.cs').read_text(encoding='utf-8')
api = (root / 'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
checks = {
    'WSS required outside localhost': 'relay.Scheme != "wss" && !localDevWs' in agent,
    'Local API loopback restriction': 'IPAddress.IsLoopback(ip)' in agent and 'TIYA_LOCAL_API_URL must point to a loopback' in agent,
    'Dedicated bearer token': 'Authorization", "Bearer " + config.Token' in agent,
    'Minimum token length': 'token.Length < 32' in agent,
    'Agent ID constrained': 'char.IsAsciiLetterOrDigit(ch)' in agent,
    'Inbound frame cap': 'const int maxBytes = 64 * 1024' in agent,
    'Outbound JSON default and screen-frame cap': 'int maxBytes = 16 * 1024' in agent and 'cancellationToken, 2_100_000' in agent,
    'Replay sequence rejected': 'inboundSequence <= lastInboundSequence' in agent,
    'Timestamp freshness checked': 'age > 300 || age < -120' in agent,
    'Explicit relay command allowlist': all(x in agent for x in ['case "relay.ping"', 'case "agent.health.request"', 'case "screen.view.start"', 'case "screen.view.stop"', 'case "screen.capture.request"', 'unsupported_message']),
    'Reconnect backoff bounded': 'Math.Min(delaySeconds * 2, 60)' in agent,
    'API loopback-only remains enforced': 'IPAddress.IsLoopback(context.Connection.RemoteIpAddress' in api,
    'API still binds to configured loopback URL': 'app.Run(apiUrl)' in api and 'must bind only to a loopback address' in api,
}
ET.parse(root / 'src/TiyaPos.RelayAgent/TiyaPos.RelayAgent.csproj')
ET.parse(root / 'src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj')
for name, passed in checks.items():
    print(('PASS' if passed else 'FAIL') + '  ' + name)
if not all(checks.values()):
    raise SystemExit(1)
print(f'PASS  {len(checks)} static checks; project XML valid')
