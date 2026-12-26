from pathlib import Path

root = Path(__file__).resolve().parents[1]
program = (root / 'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
project = (root / 'src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj').read_text(encoding='utf-8')
checks = {
    'sqlite package referenced': 'Microsoft.Data.Sqlite' in project,
    'persistent replay store registered': 'AddSingleton<TicketReplayStore>()' in program,
    'database path is relay-security.db': 'relay-security.db' in program,
    'nonce is hashed before persistence': 'SHA256.HashData(Encoding.UTF8.GetBytes(nonce))' in program,
    'unique nonce primary key': 'nonce_hash TEXT PRIMARY KEY' in program,
    'atomic insert-if-absent': 'INSERT OR IGNORE INTO consumed_ticket_nonces' in program,
    'transaction commit used': 'await tx.CommitAsync(ct)' in program,
    'expired nonce cleanup present': 'DELETE FROM consumed_ticket_nonces WHERE expires_at < $now' in program,
    'manager wake endpoint uses persistent store': 'TryConsumeAsync(ticket.Nonce, agentId, ticket.ExpiresAt' in program,
    'memory-only replay dictionary removed': 'var consumedTickets =' not in program and 'TryConsumeTicket(' not in program,
    'ticket signature fixed-time comparison retained': 'CryptographicOperations.FixedTimeEquals(expected, supplied)' in program,
    'nonce raw value not inserted into database': 'Parameters.AddWithValue("$hash", hash)' in program,
}
failed = [name for name, ok in checks.items() if not ok]
for name, ok in checks.items():
    print(('PASS' if ok else 'FAIL') + ' - ' + name)
print(f'RESULT: {len(checks)-len(failed)}/{len(checks)} passed')
if failed:
    raise SystemExit(1)
