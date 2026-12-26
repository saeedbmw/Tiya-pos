from pathlib import Path
import xml.etree.ElementTree as ET
ROOT = Path(__file__).resolve().parents[1]
src = (ROOT/'src/TiyaPos.WakeGateway/Program.cs').read_text(encoding='utf-8')
checks = {
 'standalone_project': (ROOT/'src/TiyaPos.WakeGateway/TiyaPos.WakeGateway.csproj').exists(),
 'net10_target': 'net10.0' in (ROOT/'src/TiyaPos.WakeGateway/TiyaPos.WakeGateway.csproj').read_text(),
 'explicit_private_bind': 'TIYA_WOL_BIND_URL' in src and 'wildcard/public binds are forbidden' in src,
 'lan_cidr_allowlist': 'TIYA_WOL_ALLOWED_CIDRS' in src and 'allowedCidrs.Any' in src,
 'secret_256_bit': 'secret.Length != 32' in src,
 'hmac_sha256': 'HMACSHA256.HashData' in src,
 'constant_time_signature': 'FixedTimeEquals' in src,
 'timestamp_window': '> 60' in src,
 'nonce_character_allowlist': 'char.IsAsciiLetterOrDigit' in src,
 'durable_one_time_nonce': 'NonceStore' in src and 'TryConsumeAsync' in src and 'REPLAY_DETECTED' in src and 'File.AppendAllTextAsync(full' in src,
 'target_mac_allowlist': 'TIYA_WOL_TARGETS' in src and 'ParseTargets' in src and 'nonzero unicast address' in src,
 'private_lan_cidr_bounds': 'prefix is < 16 or > 32' in src,
 'magic_packet_102_bytes': 'new byte[102]' in src and 'i < 16' in src,
 'udp_broadcast': 'EnableBroadcast = true' in src,
 'atomic_target_cooldown': 'lastSent.TryUpdate' in src and 'lastSent.TryAdd' in src,
 'audit_events': 'WakeAudit' in src and 'wol.sent' in src and 'wol.failed' in src,
 'https_non_loopback': 'HTTPS_REQUIRED_OR_TRUSTED_LAN_TLS_TERMINATION' in src,
 'no_default_secret': 'TIYA_WOL_HMAC_SECRET' in src and 'default-secret' not in src.lower(),
 'documentation_present': (ROOT/'docs/STAGE37_WAKE_GATEWAY_FA.md').exists(),
 'explicit_ip_bind': 'IPAddress.TryParse(bindUri.Host' in src,
}
ET.parse(ROOT/'src/TiyaPos.WakeGateway/TiyaPos.WakeGateway.csproj')
for k,v in checks.items(): print(('PASS' if v else 'FAIL')+' '+k)
print(f'{sum(checks.values())}/{len(checks)} checks passed')
if not all(checks.values()): raise SystemExit(1)
