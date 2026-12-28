from pathlib import Path
root=Path(__file__).resolve().parents[1]
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
js=(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_text(encoding='utf-8')
relay=(root/'src/TiyaPos.RelayServer/Program.cs').read_text(encoding='utf-8')
checks={
 'manager-owned credential listing endpoint':'/api/security/passkeys"' in api and 'WHERE manager_user_id=$u' in api,
 'revocation endpoint is manager-authorized':'/api/security/passkeys/{id:long}/revoke' in api and '.RequireAuthorization(policy=>policy.RequireRole("manager"))' in api,
 'revocation query scopes credential to manager':'c.manager_user_id=$manager' in api,
 'local revoke is idempotent':'revoked_at=COALESCE(revoked_at,$now)' in api,
 'revocation audit event':'manager_passkey.revoked' in api,
 'central sync transmits inactive state':'bool active=true' in api and 'active,issuedAt,nonce' in api,
 'central store persists active state':'active=excluded.active' in relay,
 'central authentication filters inactive credentials':'AND active=1' in relay,
 'UI loads credential list':'/api/security/passkeys' in js and 'loadPasskeyList' in js,
 'UI exposes revoke and durable background sync':'لغو دسترسی' in js and 'در صف تلاش مجدد' in js and '/revoke' in js,
 'UI confirms destructive action':'confirm(' in js,
 'remote power-on remains disabled':'remotePowerOn = false' in relay,
 'wake relay routes remain disabled':'/ws/wake/{agentId}' in relay and 'StatusCodes.Status404NotFound' in relay,
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' '+name)
print(f'{sum(checks.values())}/{len(checks)} passed')
raise SystemExit(0 if all(checks.values()) else 1)
