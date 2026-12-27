using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using System.Security.Claims;
using TiyaPos.ManagerApi;
using Fido2NetLib;
using Fido2NetLib.Objects;

var builder = WebApplication.CreateBuilder(args);
// Stage 43: strict WebAuthn relying-party configuration. Ceremonies remain disabled
// until Stage 44 wires the Fido2 verifier and one-time challenge flow.
// Stage 49: optional identity and remote access stay off in the single-store v1 profile.
var v1PasskeyEnabled = string.Equals(Environment.GetEnvironmentVariable("TIYA_V1_PASSKEY_ENABLED"), "1", StringComparison.Ordinal);
var v1RemoteAccessEnabled = string.Equals(Environment.GetEnvironmentVariable("TIYA_V1_REMOTE_ACCESS_ENABLED"), "1", StringComparison.Ordinal);
var webAuthnEnabled = v1PasskeyEnabled && string.Equals(Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_ENABLED"), "1", StringComparison.Ordinal);
var webAuthnRpId = Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_RP_ID")?.Trim().ToLowerInvariant() ?? "";
var webAuthnOrigins = (Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_ORIGINS") ?? "")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (webAuthnEnabled)
{
    if (string.IsNullOrWhiteSpace(webAuthnRpId) || webAuthnRpId.Length > 253 ||
        Uri.CheckHostName(webAuthnRpId) != UriHostNameType.Dns || webAuthnRpId.EndsWith(".", StringComparison.Ordinal))
        throw new InvalidOperationException("TIYA_WEBAUTHN_RP_ID must be a valid DNS RP ID, not a URL, IP address, or trailing-dot hostname.");
    if (webAuthnOrigins.Length == 0)
        throw new InvalidOperationException("TIYA_WEBAUTHN_ORIGINS must contain at least one exact HTTPS origin separated by semicolons.");
    foreach (var originText in webAuthnOrigins)
    {
        if (!Uri.TryCreate(originText, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) ||
            !string.IsNullOrEmpty(origin.Fragment) || origin.AbsolutePath != "/" ||
            !(origin.Host.Equals(webAuthnRpId, StringComparison.OrdinalIgnoreCase) || origin.Host.EndsWith("." + webAuthnRpId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Every TIYA_WEBAUTHN_ORIGINS entry must be an exact HTTPS origin whose host is the RP ID or a subdomain of it.");
    }
    if (!string.Equals(Environment.GetEnvironmentVariable("TIYA_REQUIRE_HTTPS"), "1", StringComparison.Ordinal))
        throw new InvalidOperationException("Passkey mode requires TIYA_REQUIRE_HTTPS=1.");
}
var requireHttpsCookies = string.Equals(Environment.GetEnvironmentVariable("TIYA_REQUIRE_HTTPS"), "1", StringComparison.Ordinal);
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-TIYA-CSRF";
    options.Cookie.Name = "TIYA.Manager.Csrf";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = requireHttpsCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.Cookie.IsEssential = true;
});
var dbPath = Environment.GetEnvironmentVariable("TIYA_DB_PATH") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIYA", "POS", "tiya-pos.db");
var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = true }.ToString();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "TIYA.Manager.Session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = requireHttpsCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.Cookie.Path = "/";
    options.Cookie.IsEssential = true;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
// Register the verifier even while disabled so endpoint dependency injection is stable;
// disabled mode uses a non-production localhost RP and all ceremonies fail closed.
builder.Services.AddFido2(options =>
{
    options.ServerDomain = webAuthnEnabled ? webAuthnRpId : "localhost";
    options.ServerName = "TIYA POS";
    options.Origins = new HashSet<string>(webAuthnEnabled ? webAuthnOrigins : new[] { "https://localhost" }, StringComparer.Ordinal);
});
var devOrigins = new[] { "http://localhost:4173", "http://127.0.0.1:4173" };
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options => options.AddPolicy("pwa-local", policy => policy
        .WithOrigins(devOrigins).WithMethods("GET", "POST").WithHeaders("Content-Type", "X-TIYA-CSRF").AllowCredentials()));
}
builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("login", limiter =>
{
    limiter.PermitLimit = 5; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0;
}));
builder.Services.AddHostedService<TiyaPos.ManagerApi.PushDeliveryWorker>();
builder.Services.AddHostedService<TiyaPos.ManagerApi.DeviceAuthorizationOutboxWorker>();
builder.Services.AddHostedService<TiyaPos.ManagerApi.PasskeyRevocationOutboxWorker>();
var app = builder.Build();
// Trust forwarded scheme/host only from the local Secure Gateway. X-Forwarded-For is
// deliberately not enabled, so the API still sees the gateway as its loopback peer.
var trustedGatewayHosts = (Environment.GetEnvironmentVariable("TIYA_TRUSTED_GATEWAY_HOSTS") ?? "")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (trustedGatewayHosts.Length > 0)
{
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost,
        ForwardLimit = 1,
        KnownProxies = { System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback },
        AllowedHosts = trustedGatewayHosts.ToList()
    });
}
var relayOriginText = Environment.GetEnvironmentVariable("TIYA_RELAY_ORIGIN")?.Trim();
var relayConnectSource = string.Empty;
if (!string.IsNullOrWhiteSpace(relayOriginText))
{
    if (!Uri.TryCreate(relayOriginText, UriKind.Absolute, out var relayOrigin) || relayOrigin.Scheme != "wss" ||
        !string.IsNullOrEmpty(relayOrigin.UserInfo) || !string.IsNullOrEmpty(relayOrigin.Query) ||
        !string.IsNullOrEmpty(relayOrigin.Fragment) || relayOrigin.AbsolutePath != "/")
        throw new InvalidOperationException("TIYA_RELAY_ORIGIN must be a WSS origin only, e.g. wss://relay.example.com.");
    relayConnectSource = " " + relayOrigin.GetLeftPart(UriPartial.Authority);
}
var relayTicketSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_TICKET_SECRET")?.Trim();
byte[]? relayTicketSecret = null;
if (!string.IsNullOrWhiteSpace(relayTicketSecretText))
{
    try { relayTicketSecret = Convert.FromHexString(relayTicketSecretText); }
    catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_TICKET_SECRET must be 64 hexadecimal characters."); }
    if (relayTicketSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_TICKET_SECRET must be exactly 256 bits.");
}
var relayDeviceSyncSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_DEVICE_SYNC_SECRET")?.Trim() ?? "";
var relayPasskeySyncSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_PASSKEY_SYNC_SECRET")?.Trim() ?? "";
byte[]? relayPasskeySyncSecret = null;
if (!string.IsNullOrWhiteSpace(relayPasskeySyncSecretText)) { try { relayPasskeySyncSecret = Convert.FromHexString(relayPasskeySyncSecretText); } catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_PASSKEY_SYNC_SECRET must be 64 hexadecimal characters."); } if (relayPasskeySyncSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_PASSKEY_SYNC_SECRET must be exactly 256 bits."); }
byte[]? relayDeviceSyncSecret = null;
if (!string.IsNullOrWhiteSpace(relayDeviceSyncSecretText))
{
    try { relayDeviceSyncSecret = Convert.FromHexString(relayDeviceSyncSecretText); }
    catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_DEVICE_SYNC_SECRET must be 64 hexadecimal characters."); }
    if (relayDeviceSyncSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_DEVICE_SYNC_SECRET must be exactly 256 bits.");
}
var relayAgentAllowlist = (Environment.GetEnvironmentVariable("TIYA_MANAGER_RELAY_AGENT_IDS") ?? "")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Where(x => x.Length is >= 3 and <= 64 && x.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
    .ToHashSet(StringComparer.Ordinal);
await using (var initDb = new SqliteConnection(connectionString))
{
    await initDb.OpenAsync();
    await using var schema = initDb.CreateCommand();
    schema.CommandText = """
      CREATE TABLE IF NOT EXISTS manager_passkey_credentials(
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        manager_user_id TEXT NOT NULL,
        credential_id BLOB NOT NULL UNIQUE,
        public_key BLOB NOT NULL,
        user_handle BLOB NOT NULL,
        sign_count INTEGER NOT NULL DEFAULT 0,
        transports_json TEXT NOT NULL DEFAULT '[]',
        friendly_name TEXT NOT NULL,
        created_at TEXT NOT NULL,
        last_used_at TEXT NULL,
        revoked_at TEXT NULL);
      CREATE INDEX IF NOT EXISTS ix_manager_passkeys_user_active
        ON manager_passkey_credentials(manager_user_id,revoked_at);
      CREATE TABLE IF NOT EXISTS manager_passkey_sync_outbox(
        id INTEGER PRIMARY KEY AUTOINCREMENT, credential_row_id INTEGER NOT NULL UNIQUE,
        state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','processing','sent')),
        attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL,
        created_at TEXT NOT NULL, sent_at TEXT NULL, last_error TEXT NULL,
        FOREIGN KEY(credential_row_id) REFERENCES manager_passkey_credentials(id));
      CREATE INDEX IF NOT EXISTS ix_manager_passkey_sync_due
        ON manager_passkey_sync_outbox(state,next_attempt_at);
      CREATE TABLE IF NOT EXISTS manager_webauthn_challenges(
        id TEXT PRIMARY KEY,
        manager_user_id TEXT NOT NULL,
        ceremony TEXT NOT NULL CHECK(ceremony IN ('registration','authentication')),
        challenge_hash BLOB NOT NULL,
        options_json TEXT NOT NULL,
        created_at TEXT NOT NULL,
        expires_at TEXT NOT NULL,
        consumed_at TEXT NULL);
      CREATE INDEX IF NOT EXISTS ix_manager_webauthn_challenges_expiry
        ON manager_webauthn_challenges(expires_at,consumed_at);
      CREATE TABLE IF NOT EXISTS manager_pairing_codes(
        id INTEGER PRIMARY KEY AUTOINCREMENT, code_hash TEXT NOT NULL UNIQUE,
        created_by TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT NULL);
      CREATE TABLE IF NOT EXISTS manager_devices(
        id INTEGER PRIMARY KEY AUTOINCREMENT, device_name TEXT NOT NULL,
        created_at TEXT NOT NULL, last_seen_at TEXT NOT NULL, is_active INTEGER NOT NULL DEFAULT 1,
        revoked_at TEXT NULL, paired_by TEXT NOT NULL, auth_revision INTEGER NOT NULL DEFAULT 0);
      CREATE INDEX IF NOT EXISTS ix_manager_devices_active ON manager_devices(is_active);
      CREATE TABLE IF NOT EXISTS manager_device_sync_outbox(
        id INTEGER PRIMARY KEY AUTOINCREMENT, device_id INTEGER NOT NULL, manager_id TEXT NOT NULL,
        is_active INTEGER NOT NULL, revision INTEGER NOT NULL,
        state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','processing','sent','dead')),
        attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL,
        created_at TEXT NOT NULL, sent_at TEXT NULL, last_error TEXT NULL,
        UNIQUE(device_id,revision));
      CREATE INDEX IF NOT EXISTS ix_manager_device_sync_due ON manager_device_sync_outbox(state,next_attempt_at);
      CREATE TABLE IF NOT EXISTS manager_notifications(
        id INTEGER PRIMARY KEY AUTOINCREMENT, source_audit_id INTEGER NOT NULL UNIQUE,
        category TEXT NOT NULL, severity TEXT NOT NULL, title TEXT NOT NULL,
        actor TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT NULL,
        created_at TEXT NOT NULL);
      CREATE INDEX IF NOT EXISTS ix_manager_notifications_created ON manager_notifications(created_at DESC);
      CREATE TABLE IF NOT EXISTS manager_notification_reads(
        notification_id INTEGER NOT NULL, manager_user_id TEXT NOT NULL, read_at TEXT NOT NULL,
        PRIMARY KEY(notification_id,manager_user_id));
      CREATE TABLE IF NOT EXISTS manager_notification_preferences(
        manager_user_id TEXT NOT NULL, category TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1,
        minimum_severity TEXT NOT NULL DEFAULT 'normal', PRIMARY KEY(manager_user_id,category));
      CREATE TABLE IF NOT EXISTS manager_notification_schedule(
        manager_user_id TEXT PRIMARY KEY, quiet_start TEXT NOT NULL DEFAULT '22:00',
        quiet_end TEXT NOT NULL DEFAULT '08:00', daily_digest_enabled INTEGER NOT NULL DEFAULT 1,
        digest_time TEXT NOT NULL DEFAULT '20:00', updated_at TEXT NOT NULL);
      CREATE TABLE IF NOT EXISTS manager_push_subscriptions(
        id INTEGER PRIMARY KEY AUTOINCREMENT, manager_user_id TEXT NOT NULL,
        endpoint_hash TEXT NOT NULL UNIQUE, encrypted_payload TEXT NOT NULL,
        created_at TEXT NOT NULL, last_seen_at TEXT NOT NULL, revoked_at TEXT NULL);
      CREATE INDEX IF NOT EXISTS ix_manager_push_subscriptions_manager
        ON manager_push_subscriptions(manager_user_id,revoked_at);
      CREATE TABLE IF NOT EXISTS manager_push_outbox(
        id INTEGER PRIMARY KEY AUTOINCREMENT, manager_user_id TEXT NOT NULL,
        notification_id INTEGER NOT NULL, payload TEXT NOT NULL,
        state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','processing','sent','dead')),
        attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at TEXT NOT NULL,
        created_at TEXT NOT NULL, sent_at TEXT NULL, last_error TEXT NULL,
        UNIQUE(manager_user_id,notification_id));
      CREATE INDEX IF NOT EXISTS ix_manager_push_outbox_due ON manager_push_outbox(state,next_attempt_at);
      CREATE TABLE IF NOT EXISTS manager_push_digest_runs(
        manager_user_id TEXT NOT NULL, local_date TEXT NOT NULL, created_at TEXT NOT NULL,
        PRIMARY KEY(manager_user_id,local_date));
      """;
    await schema.ExecuteNonQueryAsync();
    await using (var settingsSchema = initDb.CreateCommand())
    {
        settingsSchema.CommandText = "CREATE TABLE IF NOT EXISTS store_settings(settings_key TEXT PRIMARY KEY,settings_json TEXT NOT NULL,revision INTEGER NOT NULL CHECK(revision>0),updated_by TEXT NOT NULL,updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)";
        await settingsSchema.ExecuteNonQueryAsync();
    }
    // Stage 41 migration: per-device monotonic authorization revision.
    await using var columns = initDb.CreateCommand();
    columns.CommandText = "PRAGMA table_info(manager_devices)";
    var hasRevision = false;
    await using (var reader = await columns.ExecuteReaderAsync())
        while (await reader.ReadAsync()) if (string.Equals(reader.GetString(1), "auth_revision", StringComparison.OrdinalIgnoreCase)) hasRevision = true;
    if (!hasRevision)
    {
        await using var migration = initDb.CreateCommand();
        migration.CommandText = "ALTER TABLE manager_devices ADD COLUMN auth_revision INTEGER NOT NULL DEFAULT 0";
        await migration.ExecuteNonQueryAsync();
    }
    // Legacy Stage 40 rows used UTC-millisecond revisions at Relay. Seed their local
    // revision above that range once, then use strict per-device increments forever.
    await using var seedRevision = initDb.CreateCommand();
    seedRevision.CommandText = "UPDATE manager_devices SET auth_revision=$revision WHERE auth_revision=0";
    seedRevision.Parameters.AddWithValue("$revision", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    await seedRevision.ExecuteNonQueryAsync();
}
// Reconcile every previously paired device with the central Relay registry after service restart.
// This also migrates devices paired before Stage 40; revoked rows are explicitly synchronized as inactive.
if (!string.IsNullOrWhiteSpace(relayOriginText) && relayDeviceSyncSecret is not null)
{
    try
    {
        await using var syncDb = new SqliteConnection(connectionString); await syncDb.OpenAsync();
        await using var syncCmd = syncDb.CreateCommand();
        syncCmd.CommandText = "SELECT d.id,u.id,d.is_active,d.auth_revision FROM manager_devices d JOIN app_users u ON u.username=d.paired_by COLLATE NOCASE WHERE u.role='manager' ORDER BY d.id";
        var devices = new List<(long deviceId,string managerId,bool active,long revision)>();
        await using (var syncReader = await syncCmd.ExecuteReaderAsync())
            while (await syncReader.ReadAsync()) devices.Add((syncReader.GetInt64(0),syncReader.GetInt64(1).ToString(System.Globalization.CultureInfo.InvariantCulture),syncReader.GetInt32(2)==1,syncReader.GetInt64(3)));
        foreach (var device in devices)
        {
            if (await SyncRelayDeviceAsync(relayOriginText,relayDeviceSyncSecret,device.managerId,device.deviceId,device.active,device.revision)) continue;
            await using var queueDb = new SqliteConnection(connectionString); await queueDb.OpenAsync();
            await using var queue = queueDb.CreateCommand();
            queue.CommandText = "INSERT OR IGNORE INTO manager_device_sync_outbox(device_id,manager_id,is_active,revision,state,attempts,next_attempt_at,created_at) VALUES($d,$m,$a,$r,'pending',0,$n,$n)";
            queue.Parameters.AddWithValue("$d",device.deviceId); queue.Parameters.AddWithValue("$m",device.managerId); queue.Parameters.AddWithValue("$a",device.active?1:0); queue.Parameters.AddWithValue("$r",device.revision); queue.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));
            await queue.ExecuteNonQueryAsync();
            app.Logger.LogWarning("Central device authorization sync queued for device {DeviceId}; Relay remains fail-closed until sync succeeds.",device.deviceId);
        }
    }
    catch (Exception ex) { app.Logger.LogError(ex,"Central device authorization reconciliation failed; remote access may remain unavailable until the next successful sync."); }
}
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers["Content-Security-Policy"] = $"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' https://fonts.gstatic.com data:; img-src 'self' data:; connect-src 'self' http://127.0.0.1:5187 http://localhost:5187{relayConnectSource}; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
    if (context.Request.IsHttps) context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers["Cache-Control"] = "no-store, no-cache, max-age=0";
        context.Response.Headers["Pragma"] = "no-cache";
    }
    // The local service is intentionally loopback-only. Do not expose it directly to the LAN/WAN.
    if (!System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? System.Net.IPAddress.None))
    { context.Response.StatusCode = 403; return; }
    await next();
});
if (builder.Environment.IsDevelopment()) app.UseCors("pwa-local");
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && (context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE"))
    {
        // Browser-origin validation is an additional layer; antiforgery tokens remain mandatory.
        var origin = context.Request.Headers["Origin"].ToString();
        if (string.IsNullOrWhiteSpace(origin))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        var sameOrigin = Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin)
            && string.Equals(parsedOrigin.Scheme, context.Request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(parsedOrigin.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
        var allowedDevOrigin = builder.Environment.IsDevelopment() && devOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
        if (!sameOrigin && !allowedDevOrigin)
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; await context.Response.WriteAsJsonAsync(new { message = "مبدأ درخواست مجاز نیست." }); return; }
        if (string.Equals(context.Request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        try
        {
            var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        { context.Response.StatusCode = StatusCodes.Status400BadRequest; await context.Response.WriteAsJsonAsync(new { message = "اعتبار امنیتی درخواست منقضی یا نامعتبر است؛ صفحه را تازه‌سازی کنید." }); return; }
    }
    await next();
});
app.Use(async (context, next) =>
{
    // A paired-device cookie is invalidated immediately when its device is revoked.
    var deviceClaim = context.User.FindFirst("manager_device_id")?.Value;
    if (deviceClaim is not null && long.TryParse(deviceClaim, out var deviceId))
    {
        await using var checkDb = new SqliteConnection(connectionString);
        await checkDb.OpenAsync();
        await using var check = checkDb.CreateCommand();
        check.CommandText = "UPDATE manager_devices SET last_seen_at=$now WHERE id=$id AND is_active=1 AND last_seen_at<$cutoff";
        var now = DateTimeOffset.UtcNow;
        check.Parameters.AddWithValue("$now", now.ToString("O"));
        check.Parameters.AddWithValue("$id", deviceId);
        check.Parameters.AddWithValue("$cutoff", now.AddMinutes(-1).ToString("O"));
        await check.ExecuteNonQueryAsync();
        await using var verify = checkDb.CreateCommand();
        verify.CommandText = "SELECT COUNT(*) FROM manager_devices WHERE id=$id AND is_active=1";
        verify.Parameters.AddWithValue("$id", deviceId);
        if (Convert.ToInt64(await verify.ExecuteScalarAsync()) != 1)
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            context.Response.StatusCode = 401;
            return;
        }
    }
    await next();
});
app.UseAuthorization();

app.MapGet("/api/security/csrf", (IAntiforgery antiforgery, HttpContext http) =>
{
    var tokens = antiforgery.GetAndStoreTokens(http);
    http.Response.Headers["Cache-Control"] = "no-store, no-cache, max-age=0";
    return Results.Ok(new { requestToken = tokens.RequestToken });
});

app.MapGet("/api/manager/store-settings", async Task<IResult> (ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT settings_json,revision,updated_at FROM store_settings WHERE settings_key='store'";
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!reader.Read()) return Results.Ok(new { exists = false, revision = 0L, settings = (object?)null, updatedAt = (string?)null });
    JsonDocument? parsed = null;
    try { parsed = JsonDocument.Parse(reader.GetString(0)); return Results.Ok(new { exists = true, revision = reader.GetInt64(1), settings = parsed.RootElement.Clone(), updatedAt = reader.GetString(2) }); }
    finally { parsed?.Dispose(); }
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/store-settings", async Task<IResult> (StoreSettingsSyncRequest request, ClaimsPrincipal user) =>
{
    if (request.ExpectedRevision < 0 || request.ExpectedRevision > long.MaxValue - 1)
        return Results.BadRequest(new { message = "شماره نسخه ارسالی معتبر نیست." });
    if (string.IsNullOrWhiteSpace(request.StoreName) || request.StoreName.Trim().Length > 80 ||
        string.IsNullOrWhiteSpace(request.ReceiptTitle) || request.ReceiptTitle.Trim().Length > 120 ||
        request.CurrencyDisplay != "تومان" || request.LowStockThreshold is < 0 or > 100000 ||
        (!request.CashEnabled && !request.CardEnabled && !request.DebtEnabled))
        return Results.BadRequest(new { message = "مقادیر تنظیمات معتبر نیستند." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var tx = await db.BeginTransactionAsync();
    long current;
    await using (var read = db.CreateCommand())
    {
        read.Transaction = (SqliteTransaction)tx; read.CommandText = "SELECT revision FROM store_settings WHERE settings_key='store'";
        current = Convert.ToInt64(await read.ExecuteScalarAsync() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
    }
    if (current != request.ExpectedRevision)
    {
        await tx.RollbackAsync();
        return Results.Conflict(new { code = "revision_conflict", expectedRevision = request.ExpectedRevision, currentRevision = current, message = "تنظیمات در دستگاه فروشگاه تغییر کرده‌اند؛ ابتدا نسخه جدید را دریافت کنید." });
    }
    var revision = current + 1;
    var normalized = new { storeName = request.StoreName.Trim(), receiptTitle = request.ReceiptTitle.Trim(), currencyDisplay = "تومان", lowStockThreshold = request.LowStockThreshold, cashEnabled = request.CashEnabled, cardEnabled = request.CardEnabled, debtEnabled = request.DebtEnabled, schemaVersion = 1, revision };
    var json = JsonSerializer.Serialize(normalized);
    var actor = user.Identity?.Name ?? "manager";
    await using (var write = db.CreateCommand())
    {
        write.Transaction = (SqliteTransaction)tx;
        write.CommandText = "INSERT INTO store_settings(settings_key,settings_json,revision,updated_by,updated_at) VALUES('store',$json,$revision,$actor,CURRENT_TIMESTAMP) ON CONFLICT(settings_key) DO UPDATE SET settings_json=excluded.settings_json,revision=excluded.revision,updated_by=excluded.updated_by,updated_at=CURRENT_TIMESTAMP WHERE store_settings.revision=$expected";
        write.Parameters.AddWithValue("$json", json); write.Parameters.AddWithValue("$revision", revision); write.Parameters.AddWithValue("$actor", actor); write.Parameters.AddWithValue("$expected", request.ExpectedRevision);
        if (await write.ExecuteNonQueryAsync() != 1) { await tx.RollbackAsync(); return Results.Conflict(new { code = "revision_conflict", message = "تنظیمات هم‌زمان تغییر کرده‌اند؛ نسخه جدید را دریافت کنید." }); }
    }
    await using (var audit = db.CreateCommand())
    {
        audit.Transaction = (SqliteTransaction)tx;
        audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'store_settings.synced_from_manager','store_settings','store',$details)";
        audit.Parameters.AddWithValue("$actor", actor); audit.Parameters.AddWithValue("$details", JsonSerializer.Serialize(new { revision, source = "manager_pwa" })); await audit.ExecuteNonQueryAsync();
    }
    await tx.CommitAsync();
    return Results.Ok(new { status = "saved", revision, settings = normalized });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/health", () => Results.Ok(new { status = "online", service = "TIYA Manager API" }));
app.MapGet("/api/app/features", () => Results.Ok(new { profile = "tiya-pos-single-store-v1", remoteAccessEnabled = v1RemoteAccessEnabled, passkeysEnabled = webAuthnEnabled, remotePowerOn = false }));
// Exposes readiness only; it never exposes credential material or challenge values.
app.MapGet("/api/security/passkeys/status", async (ClaimsPrincipal user) =>
{
    var managerId = ManagerKey(user);
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM manager_passkey_credentials WHERE manager_user_id=$u AND revoked_at IS NULL";
    cmd.Parameters.AddWithValue("$u", managerId);
    var count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
    return Results.Ok(new { enabled = webAuthnEnabled, ceremoniesReady = webAuthnEnabled, rpId = webAuthnEnabled ? webAuthnRpId : null, activeCredentials = count, note = webAuthnEnabled ? "ثبت و احراز هویت Passkey فعال است." : "برای فعال‌سازی، تنظیمات HTTPS و RP را تکمیل کنید." });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Stage 47: manager-owned Passkey inventory and revocation.
app.MapGet("/api/security/passkeys", async (ClaimsPrincipal user) =>
{
    if (!webAuthnEnabled) return Results.Problem("مدیریت Passkey در پروفایل نسخه اول فعال نیست.", statusCode: 503);
    var managerId=ManagerKey(user);
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT c.id,c.friendly_name,c.created_at,c.last_used_at,c.revoked_at,COALESCE(o.state,CASE WHEN c.revoked_at IS NULL THEN 'not_required' ELSE 'pending' END) FROM manager_passkey_credentials c LEFT JOIN manager_passkey_sync_outbox o ON o.credential_row_id=c.id WHERE c.manager_user_id=$u ORDER BY c.created_at DESC";
    cmd.Parameters.AddWithValue("$u",managerId);
    var items=new List<object>();
    await using var r=await cmd.ExecuteReaderAsync();
    while(await r.ReadAsync()) items.Add(new { id=r.GetInt64(0), name=r.GetString(1), createdAt=r.GetString(2), lastUsedAt=r.IsDBNull(3)?null:r.GetString(3), revokedAt=r.IsDBNull(4)?null:r.GetString(4), active=r.IsDBNull(4), syncState=r.GetString(5) });
    return Results.Ok(items);
}).RequireAuthorization(policy=>policy.RequireRole("manager"));

app.MapPost("/api/security/passkeys/{id:long}/revoke", async (long id, ClaimsPrincipal user) =>
{
    if (!webAuthnEnabled) return Results.Problem("مدیریت Passkey در پروفایل نسخه اول فعال نیست.", statusCode: 503);
    var managerId=ManagerKey(user); var actor=user.Identity?.Name??"manager";
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    string friendlyName; byte[] credentialId;
    await using(var q=db.CreateCommand())
    {
        q.CommandText="SELECT c.friendly_name,c.credential_id FROM manager_passkey_credentials c JOIN app_users u ON u.id=c.manager_user_id WHERE c.id=$id AND c.manager_user_id=$manager AND u.role='manager'";
        q.Parameters.AddWithValue("$id",id); q.Parameters.AddWithValue("$manager",managerId);
        await using var r=await q.ExecuteReaderAsync(); if(!await r.ReadAsync()) return Results.NotFound();
        friendlyName=r.GetString(0); credentialId=(byte[])r[1];
    }
    var now=DateTimeOffset.UtcNow.ToString("O");
    await using(var tx=await db.BeginTransactionAsync())
    {
        await using var update=db.CreateCommand(); update.Transaction=(SqliteTransaction)tx;
        update.CommandText="UPDATE manager_passkey_credentials SET revoked_at=COALESCE(revoked_at,$now) WHERE id=$id AND manager_user_id=$manager";
        update.Parameters.AddWithValue("$now",now); update.Parameters.AddWithValue("$id",id); update.Parameters.AddWithValue("$manager",managerId); await update.ExecuteNonQueryAsync();
        await using var enqueue=db.CreateCommand(); enqueue.Transaction=(SqliteTransaction)tx;
        enqueue.CommandText="INSERT INTO manager_passkey_sync_outbox(credential_row_id,state,attempts,next_attempt_at,created_at) VALUES($id,'pending',0,$now,$now) ON CONFLICT(credential_row_id) DO UPDATE SET state=CASE WHEN manager_passkey_sync_outbox.state='sent' THEN 'pending' ELSE manager_passkey_sync_outbox.state END,next_attempt_at=CASE WHEN manager_passkey_sync_outbox.state='sent' THEN excluded.next_attempt_at ELSE manager_passkey_sync_outbox.next_attempt_at END,last_error=CASE WHEN manager_passkey_sync_outbox.state='sent' THEN NULL ELSE manager_passkey_sync_outbox.last_error END";
        enqueue.Parameters.AddWithValue("$id",id); enqueue.Parameters.AddWithValue("$now",now); await enqueue.ExecuteNonQueryAsync();
        await using var audit=db.CreateCommand(); audit.Transaction=(SqliteTransaction)tx;
        audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'manager_passkey.revoked','manager_passkey',$entity,$details)";
        audit.Parameters.AddWithValue("$actor",actor); audit.Parameters.AddWithValue("$entity",Base64UrlEncode(credentialId)); audit.Parameters.AddWithValue("$details",JsonSerializer.Serialize(new { friendlyName, credentialRowId=id, centralSync="queued" })); await audit.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }
    // Local revocation and durable retry intent commit atomically. Central delivery is asynchronous.
    return Results.Ok(new { status="revoked", localRevoked=true, centralSynced=false, queued=true, retryable=true });
}).RequireAuthorization(policy=>policy.RequireRole("manager"));

// Stage 44: registration options are available only to an authenticated manager.
app.MapPost("/api/security/passkeys/register/options", async (ClaimsPrincipal user, IFido2? fido2) =>
{
    if (!webAuthnEnabled || fido2 is null) return Results.Problem("Passkey روی سرور فعال نشده است.", statusCode:503);
    var managerId = ManagerKey(user); var username = user.Identity?.Name ?? "manager";
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    var credentialIds = new List<PublicKeyCredentialDescriptor>();
    await using (var read = db.CreateCommand())
    {
        read.CommandText = "SELECT credential_id FROM manager_passkey_credentials WHERE manager_user_id=$u AND revoked_at IS NULL";
        read.Parameters.AddWithValue("$u", managerId);
        await using var rr = await read.ExecuteReaderAsync();
        while (await rr.ReadAsync()) credentialIds.Add(new PublicKeyCredentialDescriptor((byte[])rr[0]));
    }
    var options = fido2.RequestNewCredential(new RequestNewCredentialParams
    {
        User = new Fido2User { DisplayName = user.FindFirst("display_name")?.Value ?? username, Name = username, Id = Encoding.UTF8.GetBytes(managerId) },
        ExcludeCredentials = credentialIds,
        AttestationPreference = AttestationConveyancePreference.None,
        AuthenticatorSelection = new AuthenticatorSelection { ResidentKey = ResidentKeyRequirement.Required, UserVerification = UserVerificationRequirement.Required }
    });
    var challengeId = await StoreWebAuthnChallengeAsync(db, managerId, "registration", options.ToJson(), TimeSpan.FromMinutes(5));
    return Results.Ok(new { challengeId, options });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/security/passkeys/register/complete", async (PasskeyRegistrationRequest request, ClaimsPrincipal user, IFido2? fido2) =>
{
    if (!webAuthnEnabled || fido2 is null) return Results.Problem("Passkey روی سرور فعال نشده است.", statusCode:503);
    if (string.IsNullOrWhiteSpace(request.ChallengeId) || request.FriendlyName?.Length > 80) return Results.BadRequest(new { message="درخواست ثبت Passkey معتبر نیست." });
    var managerId = ManagerKey(user); var username = user.Identity?.Name ?? "manager";
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    var stored = await ConsumeWebAuthnChallengeAsync(db, request.ChallengeId, managerId, "registration");
    if (stored is null) return Results.BadRequest(new { message="درخواست ثبت منقضی شده یا قبلاً مصرف شده است." });
    try
    {
        var options = CredentialCreateOptions.FromJson(stored.Value.optionsJson);
        IsCredentialIdUniqueToUserAsyncDelegate unique = async (args, ct) =>
        {
            await using var check = new SqliteConnection(connectionString); await check.OpenAsync(); await using var cmd = check.CreateCommand();
            cmd.CommandText="SELECT COUNT(*) FROM manager_passkey_credentials WHERE credential_id=$id"; cmd.Parameters.AddWithValue("$id",args.CredentialId);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 0;
        };
        var credential = await fido2.MakeNewCredentialAsync(new MakeNewCredentialParams { AttestationResponse=request.Response, OriginalOptions=options, IsCredentialIdUniqueToUserCallback=unique });
        await using var insert = db.CreateCommand();
        insert.CommandText="INSERT INTO manager_passkey_credentials(manager_user_id,credential_id,public_key,user_handle,sign_count,transports_json,friendly_name,created_at) VALUES($u,$id,$pk,$uh,$sc,'[]',$name,$now)";
        insert.Parameters.AddWithValue("$u",managerId); insert.Parameters.AddWithValue("$id",credential.Id); insert.Parameters.AddWithValue("$pk",credential.PublicKey); insert.Parameters.AddWithValue("$uh",credential.User.Id); insert.Parameters.AddWithValue("$sc",(long)credential.SignCount);
        insert.Parameters.AddWithValue("$name",string.IsNullOrWhiteSpace(request.FriendlyName)?"Passkey":request.FriendlyName.Trim()); insert.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToString("O")); await insert.ExecuteNonQueryAsync();
        var centralSynced = await SyncCentralPasskeyAsync(relayOriginText, relayPasskeySyncSecret, managerId, username, credential.Id, credential.PublicKey, credential.User.Id, credential.SignCount);
        await using(var audit=db.CreateCommand()) { audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_passkey.registered','manager_passkey',$id,$d)"; audit.Parameters.AddWithValue("$a",user.Identity?.Name??"manager"); audit.Parameters.AddWithValue("$id",Base64UrlEncode(credential.Id)); audit.Parameters.AddWithValue("$d",JsonSerializer.Serialize(new { friendlyName=request.FriendlyName??"Passkey" })); await audit.ExecuteNonQueryAsync(); }
        return Results.Ok(new { status="registered", credentialId=Base64UrlEncode(credential.Id), centralSynced, centralIdentityReady=centralSynced });
    }
    catch (Exception ex) when (ex is Fido2VerificationException or ArgumentException or FormatException)
    { return Results.BadRequest(new { message="اعتبارسنجی Passkey ناموفق بود." }); }
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Username-first assertion ceremony; only active manager credentials are eligible.
app.MapPost("/api/security/passkeys/auth/options", async (PasskeyAuthOptionsRequest request, IFido2? fido2) =>
{
    if (!webAuthnEnabled || fido2 is null) return Results.Problem("Passkey روی سرور فعال نشده است.", statusCode:503);
    if (string.IsNullOrWhiteSpace(request.Username) || request.Username.Length > 120) return Results.BadRequest(new { message="نام کاربری معتبر نیست." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    string? managerId=null;
    await using (var findUser=db.CreateCommand())
    { findUser.CommandText="SELECT id FROM app_users WHERE username=$u COLLATE NOCASE AND role='manager' AND is_active=1"; findUser.Parameters.AddWithValue("$u",request.Username.Trim()); var value=await findUser.ExecuteScalarAsync(); if(value is not null && value is not DBNull) managerId=Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture); }
    if (managerId is null) return Results.Unauthorized();
    var allowed=new List<PublicKeyCredentialDescriptor>();
    await using (var read=db.CreateCommand())
    { read.CommandText="SELECT credential_id FROM manager_passkey_credentials WHERE manager_user_id=$u AND revoked_at IS NULL"; read.Parameters.AddWithValue("$u",managerId); await using var rr=await read.ExecuteReaderAsync(); while(await rr.ReadAsync()) allowed.Add(new PublicKeyCredentialDescriptor((byte[])rr[0])); }
    if (allowed.Count==0) return Results.Unauthorized();
    var options=fido2.GetAssertionOptions(new GetAssertionOptionsParams { AllowedCredentials=allowed, UserVerification=UserVerificationRequirement.Required });
    var challengeId=await StoreWebAuthnChallengeAsync(db,managerId,"authentication",options.ToJson(),TimeSpan.FromMinutes(2));
    return Results.Ok(new { challengeId, managerId, options });
}).RequireRateLimiting("login");

app.MapPost("/api/security/passkeys/auth/complete", async (PasskeyAuthenticationRequest request, HttpContext http, IFido2? fido2) =>
{
    if (!webAuthnEnabled || fido2 is null) return Results.Problem("Passkey روی سرور فعال نشده است.", statusCode:503);
    if (string.IsNullOrWhiteSpace(request.ChallengeId)) return Results.BadRequest(new { message="شناسه درخواست معتبر نیست." });
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    var stored=await ConsumeWebAuthnChallengeAsync(db,request.ChallengeId,request.ManagerId,"authentication");
    if(stored is null) return Results.Unauthorized();
    try
    {
        var options=AssertionOptions.FromJson(stored.Value.optionsJson);
        await using var credentialQuery=db.CreateCommand(); credentialQuery.CommandText="SELECT id,manager_user_id,credential_id,public_key,user_handle,sign_count FROM manager_passkey_credentials WHERE credential_id=$id AND manager_user_id=$u AND revoked_at IS NULL";
        credentialQuery.Parameters.AddWithValue("$id",request.Response.RawId); credentialQuery.Parameters.AddWithValue("$u",request.ManagerId);
        long rowId; byte[] credentialId,publicKey,userHandle; uint counter;
        await using(var cr=await credentialQuery.ExecuteReaderAsync())
        { if(!await cr.ReadAsync()) return Results.Unauthorized(); rowId=cr.GetInt64(0); credentialId=(byte[])cr[2]; publicKey=(byte[])cr[3]; userHandle=(byte[])cr[4]; counter=checked((uint)Math.Clamp(cr.GetInt64(5),0,uint.MaxValue)); }
        IsUserHandleOwnerOfCredentialIdAsync owner= (args,ct) => Task.FromResult((args.UserHandle is null || args.UserHandle.Length==0 || CryptographicOperations.FixedTimeEquals(args.UserHandle,userHandle)) && CryptographicOperations.FixedTimeEquals(args.CredentialId,credentialId));
        var verified=await fido2.MakeAssertionAsync(new MakeAssertionParams { AssertionResponse=request.Response, OriginalOptions=options, StoredPublicKey=publicKey, StoredSignatureCounter=counter, IsUserHandleOwnerOfCredentialIdCallback=owner });
        await using(var update=db.CreateCommand())
        { update.CommandText="UPDATE manager_passkey_credentials SET sign_count=$c,last_used_at=$n WHERE id=$id AND revoked_at IS NULL"; update.Parameters.AddWithValue("$c",(long)verified.SignCount); update.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); update.Parameters.AddWithValue("$id",rowId); if(await update.ExecuteNonQueryAsync()!=1) return Results.Unauthorized(); }
        await using var userQuery=db.CreateCommand(); userQuery.CommandText="SELECT id,username,display_name FROM app_users WHERE id=$id AND role='manager' AND is_active=1"; userQuery.Parameters.AddWithValue("$id",request.ManagerId);
        long userId; string username,displayName;
        await using(var ur=await userQuery.ExecuteReaderAsync()) { if(!await ur.ReadAsync()) return Results.Unauthorized(); userId=ur.GetInt64(0); username=ur.GetString(1); displayName=ur.GetString(2); }
        var claims=new List<Claim>{new(ClaimTypes.NameIdentifier,userId.ToString()),new(ClaimTypes.Name,username),new("display_name",displayName),new(ClaimTypes.Role,"manager")};
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(new ClaimsIdentity(claims,CookieAuthenticationDefaults.AuthenticationScheme)));
        await using(var audit=db.CreateCommand()) { audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_passkey.login_success','app_user',$id,'{\"source\":\"passkey\"}')"; audit.Parameters.AddWithValue("$a",username); audit.Parameters.AddWithValue("$id",userId.ToString()); await audit.ExecuteNonQueryAsync(); }
        return Results.Ok(new { status="authenticated",username,displayName,role="manager" });
    }
    catch (Exception ex) when (ex is Fido2VerificationException or ArgumentException or FormatException)
    { return Results.Unauthorized(); }
}).RequireRateLimiting("login");

// A manager creates a short-lived, single-use pairing code on a trusted session.
app.MapPost("/api/devices/pairing-code", async (ClaimsPrincipal user) =>
{
    var code = RandomNumberGenerator.GetInt32(10_000_000, 100_000_000).ToString();
    var now = DateTimeOffset.UtcNow;
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using (var cleanup = db.CreateCommand())
    { cleanup.CommandText = "DELETE FROM manager_pairing_codes WHERE expires_at<$n OR used_at IS NOT NULL"; cleanup.Parameters.AddWithValue("$n", now.ToString("O")); await cleanup.ExecuteNonQueryAsync(); }
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO manager_pairing_codes(code_hash,created_by,created_at,expires_at) VALUES($h,$u,$n,$e)";
    cmd.Parameters.AddWithValue("$h", hash); cmd.Parameters.AddWithValue("$u", user.Identity?.Name ?? "manager");
    cmd.Parameters.AddWithValue("$n", now.ToString("O")); cmd.Parameters.AddWithValue("$e", now.AddMinutes(5).ToString("O"));
    await cmd.ExecuteNonQueryAsync();
    return Results.Ok(new { code, expiresInSeconds = 300, message = "این کد فقط یک‌بار و تا پنج دقیقه معتبر است." });
}).RequireAuthorization(policy => policy.RequireRole("manager")).RequireRateLimiting("login");

// Pairing redeems the code exactly once and issues a device-bound HttpOnly session cookie.
app.MapPost("/api/devices/pair", async (PairDeviceRequest request, HttpContext http) =>
{
    if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.DeviceName))
        return Results.BadRequest(new { message = "کد و نام دستگاه الزامی است." });
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Code.Trim())));
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var tx = await db.BeginTransactionAsync();
    await using var redeem = db.CreateCommand(); redeem.Transaction = (SqliteTransaction)tx;
    redeem.CommandText = "SELECT id,created_by FROM manager_pairing_codes WHERE code_hash=$h AND used_at IS NULL AND expires_at>$n";
    redeem.Parameters.AddWithValue("$h", hash); redeem.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
    string? creator = null; long pairingId = 0;
    await using (var reader = await redeem.ExecuteReaderAsync())
    { if (await reader.ReadAsync()) { pairingId = reader.GetInt64(0); creator = reader.GetString(1); } }
    if (pairingId == 0) { await tx.RollbackAsync(); return Results.Unauthorized(); }
    await using var consume = db.CreateCommand(); consume.Transaction = (SqliteTransaction)tx;
    consume.CommandText = "UPDATE manager_pairing_codes SET used_at=$n WHERE id=$id AND used_at IS NULL";
    consume.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); consume.Parameters.AddWithValue("$id", pairingId);
    if (await consume.ExecuteNonQueryAsync() != 1) { await tx.RollbackAsync(); return Results.Unauthorized(); }
    await using var add = db.CreateCommand(); add.Transaction = (SqliteTransaction)tx;
    add.CommandText = "INSERT INTO manager_devices(device_name,created_at,last_seen_at,paired_by,auth_revision) VALUES($d,$n,$n,$u,1); SELECT last_insert_rowid();";
    add.Parameters.AddWithValue("$d", request.DeviceName.Trim()[..Math.Min(request.DeviceName.Trim().Length, 80)]);
    add.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); add.Parameters.AddWithValue("$u", creator!);
    var deviceId = Convert.ToInt64(await add.ExecuteScalarAsync());
    await using var audit = db.CreateCommand(); audit.Transaction = (SqliteTransaction)tx;
    audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_device.paired','manager_device',$id,$d)";
    audit.Parameters.AddWithValue("$a", creator!); audit.Parameters.AddWithValue("$id", deviceId.ToString()); audit.Parameters.AddWithValue("$d", "{\"source\":\"one_time_pairing_code\"}");
    await audit.ExecuteNonQueryAsync(); await tx.CommitAsync();
    var ownerId = await ResolveManagerIdAsync(connectionString, creator!);
    var relayConfigured = !string.IsNullOrWhiteSpace(relayOriginText) || relayDeviceSyncSecret is not null;
    if (relayConfigured && (ownerId is null || !await SyncRelayDeviceAsync(relayOriginText, relayDeviceSyncSecret, ownerId!, deviceId, true, 1)))
    {
        await using var disableDb = new SqliteConnection(connectionString); await disableDb.OpenAsync(); await using var disable = disableDb.CreateCommand();
        disable.CommandText = "UPDATE manager_devices SET is_active=0,revoked_at=$n,auth_revision=auth_revision+1 WHERE id=$id"; disable.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); disable.Parameters.AddWithValue("$id",deviceId); await disable.ExecuteNonQueryAsync();
        if (ownerId is not null)
        {
            await using var queueDb = new SqliteConnection(connectionString); await queueDb.OpenAsync();
            await using var queue = queueDb.CreateCommand();
            queue.CommandText = "INSERT OR IGNORE INTO manager_device_sync_outbox(device_id,manager_id,is_active,revision,state,attempts,next_attempt_at,created_at) SELECT id,$m,0,auth_revision,'pending',0,$n,$n FROM manager_devices WHERE id=$d";
            queue.Parameters.AddWithValue("$m",ownerId); queue.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); queue.Parameters.AddWithValue("$d",deviceId); await queue.ExecuteNonQueryAsync();
        }
        return Results.Problem("ثبت دستگاه در سرویس مرکزی انجام نشد؛ دستگاه محلی غیرفعال و وضعیت لغو دسترسی در صف پایدار همگام‌سازی قرار گرفت.", statusCode:503);
    }
    var claims = new[] { new Claim(ClaimTypes.NameIdentifier, "device:" + deviceId), new Claim(ClaimTypes.Name, request.DeviceName.Trim()), new Claim(ClaimTypes.Role, "manager"), new Claim("manager_device_id", deviceId.ToString()) };
    await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Ok(new { status = "paired", deviceName = request.DeviceName.Trim() });
}).RequireRateLimiting("login");

app.MapGet("/api/devices", async () =>
{
    var items = new List<object>();
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,device_name,created_at,last_seen_at,is_active FROM manager_devices ORDER BY created_at DESC";
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) items.Add(new { id = r.GetInt64(0), name = r.GetString(1), createdAt = r.GetString(2), lastSeenAt = r.GetString(3), isActive = r.GetInt32(4) == 1 });
    return Results.Ok(items);
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/devices/{id:long}/revoke", async (long id, ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var tx = await db.BeginTransactionAsync();
    string? ownerName = null; string? ownerManagerId = null; long authRevision = 0;
    await using (var owner = db.CreateCommand())
    {
        owner.Transaction=(SqliteTransaction)tx;
        owner.CommandText="SELECT d.paired_by,u.id FROM manager_devices d JOIN app_users u ON u.username=d.paired_by COLLATE NOCASE WHERE d.id=$id AND d.is_active=1 AND u.role='manager'";
        owner.Parameters.AddWithValue("$id",id);
        await using var ownerReader = await owner.ExecuteReaderAsync();
        if (await ownerReader.ReadAsync()) { ownerName=ownerReader.GetString(0); ownerManagerId=ownerReader.GetInt64(1).ToString(System.Globalization.CultureInfo.InvariantCulture); }
    }
    await using var cmd = db.CreateCommand(); cmd.Transaction = (SqliteTransaction)tx;
    cmd.CommandText = "UPDATE manager_devices SET is_active=0,revoked_at=$n,auth_revision=auth_revision+1 WHERE id=$id AND is_active=1";
    cmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$id", id);
    if (await cmd.ExecuteNonQueryAsync() == 0) { await tx.RollbackAsync(); return Results.NotFound(new { message = "دستگاه فعال پیدا نشد." }); }
    await using (var revisionCmd = db.CreateCommand())
    {
        revisionCmd.Transaction = (SqliteTransaction)tx;
        revisionCmd.CommandText = "SELECT auth_revision FROM manager_devices WHERE id=$id";
        revisionCmd.Parameters.AddWithValue("$id", id);
        authRevision = Convert.ToInt64(await revisionCmd.ExecuteScalarAsync());
    }
    await using var audit = db.CreateCommand(); audit.Transaction = (SqliteTransaction)tx;
    audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_device.revoked','manager_device',$id,'{}')";
    audit.Parameters.AddWithValue("$a", user.Identity?.Name ?? "manager"); audit.Parameters.AddWithValue("$id", id.ToString()); await audit.ExecuteNonQueryAsync();
    var relayConfigured = !string.IsNullOrWhiteSpace(relayOriginText) && relayDeviceSyncSecret is not null;
    if (relayConfigured && ownerManagerId is not null)
    {
        await using var enqueue = db.CreateCommand(); enqueue.Transaction=(SqliteTransaction)tx;
        enqueue.CommandText="INSERT OR IGNORE INTO manager_device_sync_outbox(device_id,manager_id,is_active,revision,state,attempts,next_attempt_at,created_at) VALUES($d,$m,0,$r,'pending',0,$n,$n)";
        enqueue.Parameters.AddWithValue("$d",id); enqueue.Parameters.AddWithValue("$m",ownerManagerId); enqueue.Parameters.AddWithValue("$r",authRevision);
        enqueue.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); await enqueue.ExecuteNonQueryAsync();
    }
    await tx.CommitAsync();
    if (!relayConfigured) return Results.Ok(new { status = "revoked", relaySync = "not_configured" });
    if (ownerManagerId is null) return Results.Problem("شناسه مدیر دستگاه پیدا نشد؛ همگام‌سازی مرکزی در صف قرار نگرفت.", statusCode:503);
    return Results.Accepted(value: new { status = "revoked", relaySync = "queued", revision = authRevision, message = "لغو دسترسی محلی ثبت شد؛ همگام‌سازی مرکزی به‌صورت پایدار در حال تلاش مجدد است." });
}).RequireAuthorization(policy => policy.RequireRole("manager"));
app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext http) =>
{
    if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password)) return Results.BadRequest(new { message = "نام کاربری و رمز عبور الزامی است." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT id,username,display_name,password_hash,role,is_active,failed_attempts,lock_until FROM app_users WHERE username=$u COLLATE NOCASE";
    cmd.Parameters.AddWithValue("$u", request.Username.Trim());
    await using var r = await cmd.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return Results.Unauthorized();
    var id = r.GetInt64(0); var username = r.GetString(1); var display = r.GetString(2); var hash = r.GetString(3);
    var role = r.GetString(4); var active = r.GetInt32(5) == 1; var failures = r.GetInt32(6);
    var lockText = r.IsDBNull(7) ? null : r.GetString(7); await r.CloseAsync();
    if (!active || role != "manager") return Results.Unauthorized();
    if (DateTimeOffset.TryParse(lockText, out var lockedUntil) && lockedUntil > DateTimeOffset.UtcNow)
        return Results.Json(new { message = "حساب موقتاً قفل است.", lockedUntil }, statusCode: 423);
    if (!VerifyPassword(request.Password, hash))
    {
        failures++;
        var newLock = failures >= 5 ? DateTimeOffset.UtcNow.AddMinutes(5) : (DateTimeOffset?)null;
        await using var fail = db.CreateCommand();
        fail.CommandText = "UPDATE app_users SET failed_attempts=$f,lock_until=$l WHERE id=$id";
        fail.Parameters.AddWithValue("$f", newLock.HasValue ? 0 : failures);
        fail.Parameters.AddWithValue("$l", newLock?.ToString("O") ?? (object)DBNull.Value); fail.Parameters.AddWithValue("$id", id);
        await fail.ExecuteNonQueryAsync();
        await using (var audit = db.CreateCommand())
        { audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_pwa.login_failed','app_user',$id,$d)"; audit.Parameters.AddWithValue("$a", username); audit.Parameters.AddWithValue("$id", id.ToString()); audit.Parameters.AddWithValue("$d", "{\"source\":\"manager_pwa\"}"); await audit.ExecuteNonQueryAsync(); }
        return newLock.HasValue ? Results.Json(new { message = "به‌دلیل پنج تلاش ناموفق، حساب برای پنج دقیقه قفل شد." }, statusCode: 423) : Results.Unauthorized();
    }
    await using (var reset = db.CreateCommand())
    { reset.CommandText = "UPDATE app_users SET failed_attempts=0,lock_until=NULL WHERE id=$id"; reset.Parameters.AddWithValue("$id", id); await reset.ExecuteNonQueryAsync(); }
    await using (var audit = db.CreateCommand())
    { audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_pwa.login_success','app_user',$id,$d)"; audit.Parameters.AddWithValue("$a", username); audit.Parameters.AddWithValue("$id", id.ToString()); audit.Parameters.AddWithValue("$d", "{\"source\":\"manager_pwa\"}"); await audit.ExecuteNonQueryAsync(); }
    var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()), new(ClaimTypes.Name, username), new("display_name", display), new(ClaimTypes.Role, "manager") };
    // Preserve a previously paired browser identity only when it is still active and was paired by this manager.
    var pairedDeviceText = http.User.FindFirst("manager_device_id")?.Value;
    if (long.TryParse(pairedDeviceText, out var pairedDeviceId))
    {
        await using var pairedCheck = db.CreateCommand();
        pairedCheck.CommandText = "SELECT COUNT(*) FROM manager_devices WHERE id=$id AND is_active=1 AND paired_by=$u";
        pairedCheck.Parameters.AddWithValue("$id", pairedDeviceId); pairedCheck.Parameters.AddWithValue("$u", username);
        if (Convert.ToInt64(await pairedCheck.ExecuteScalarAsync()) == 1) claims.Add(new Claim("manager_device_id", pairedDeviceId.ToString()));
    }
    await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Ok(new { username, displayName = display, role = "manager" });
}).RequireRateLimiting("login");

app.MapPost("/api/auth/logout", async (HttpContext http) => { await http.SignOutAsync(); return Results.Ok(new { status = "signed_out" }); }).RequireAuthorization();
app.MapGet("/api/auth/me", (ClaimsPrincipal user) => Results.Ok(new { username = user.Identity?.Name, displayName = user.FindFirst("display_name")?.Value, role = "manager" })).RequireAuthorization();
app.MapPost("/api/manager/relay/ticket", async (RelayTicketRequest request, ClaimsPrincipal user, HttpContext http) =>
{
    if (!v1RemoteAccessEnabled) return Results.Problem("دسترسی راه دور در پروفایل نسخه اول غیرفعال است.", statusCode: 503);
    if (relayTicketSecret is null || string.IsNullOrWhiteSpace(relayOriginText))
        return Results.Problem("اتصال Relay هنوز در تنظیمات سرور فعال نشده است.", statusCode: 503);
    var deviceText = user.FindFirst("manager_device_id")?.Value;
    if (!long.TryParse(deviceText, out var deviceId) || deviceId <= 0)
        return Results.Forbid();
    var agentId = (request.AgentId ?? "").Trim();
    if (agentId.Length is < 3 or > 64 || !agentId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || !relayAgentAllowlist.Contains(agentId))
        return Results.NotFound(new { message = "دستگاه فروشگاه در فهرست مجاز این سرور نیست." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    // Resolve the numeric manager account through the active paired-device ownership.
    // Pair-device cookies intentionally use a device:ID NameIdentifier, not the user ID.
    await using var deviceCheck = db.CreateCommand();
    deviceCheck.CommandText = "SELECT u.id FROM manager_devices d JOIN app_users u ON u.username=d.paired_by COLLATE NOCASE WHERE d.id=$id AND d.is_active=1 AND u.is_active=1 AND u.role='manager' LIMIT 1";
    deviceCheck.Parameters.AddWithValue("$id", deviceId);
    var managerIdValue = await deviceCheck.ExecuteScalarAsync();
    if (managerIdValue is null || managerIdValue is DBNull) return Results.Forbid();
    var managerId = Convert.ToString(managerIdValue, System.Globalization.CultureInfo.InvariantCulture)!;
    var now = DateTimeOffset.UtcNow;
    var ticket = new RelayTicketPayload(managerId, deviceId.ToString(), agentId, now.AddSeconds(60).ToUnixTimeSeconds(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
    var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(ticket));
    var signature = Base64UrlEncode(HMACSHA256.HashData(relayTicketSecret, Encoding.UTF8.GetBytes(payload)));
    await using var audit = db.CreateCommand();
    audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'manager_relay.ticket_issued','relay_agent',$id,$d)";
    audit.Parameters.AddWithValue("$a", user.Identity?.Name ?? managerId); audit.Parameters.AddWithValue("$id", agentId);
    audit.Parameters.AddWithValue("$d", JsonSerializer.Serialize(new { deviceId, expiresInSeconds = 60, transport = "websocket_subprotocol" }));
    await audit.ExecuteNonQueryAsync();
    return Results.Ok(new { ticket = payload + "." + signature, expiresInSeconds = 60, websocketUrl = relayOriginText.TrimEnd('/') + "/ws/manager/" + Uri.EscapeDataString(agentId), subprotocol = "tiya-relay.v1" });
}).RequireAuthorization(policy => policy.RequireRole("manager")).RequireRateLimiting("login");

app.MapGet("/api/manager/summary", async (DateOnly? from, DateOnly? to, ClaimsPrincipal user) =>
{
    var start = from ?? DateOnly.FromDateTime(DateTime.Today); var end = to ?? DateOnly.FromDateTime(DateTime.Today);
    if (end < start) return Results.BadRequest(new { message = "بازهٔ تاریخ نامعتبر است." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = """
      WITH s AS (SELECT id,subtotal_toman,discount_toman,total_toman FROM sales WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day')),
      rr AS (SELECT returned_value_toman FROM sales_returns WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day'))
      SELECT (SELECT COUNT(*) FROM s),COALESCE((SELECT SUM(total_toman) FROM s),0)-COALESCE((SELECT SUM(returned_value_toman) FROM rr),0),
      COALESCE((SELECT SUM(amount_toman) FROM expenses WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day')),0),
      (SELECT COUNT(*) FROM variants WHERE is_active=1 AND stock_quantity<=min_stock_quantity)
      """;
    cmd.Parameters.AddWithValue("$f", start.ToString("yyyy-MM-dd")); cmd.Parameters.AddWithValue("$t", end.ToString("yyyy-MM-dd"));
    await using var r = await cmd.ExecuteReaderAsync(); await r.ReadAsync();
    return Results.Ok(new { from = start.ToString("yyyy-MM-dd"), to = end.ToString("yyyy-MM-dd"), salesCount = r.GetInt64(0), netSalesToman = r.GetInt64(1), expensesToman = r.GetInt64(2), lowStockVariants = r.GetInt64(3) });
}).RequireAuthorization(policy => policy.RequireRole("manager"));


// Manager-only reporting and operational notifications. All queries are read-only and no-store.
app.MapGet("/api/manager/report", async (DateOnly? from, DateOnly? to, ClaimsPrincipal user) =>
{
    var start = from ?? DateOnly.FromDateTime(DateTime.Today.AddDays(-6));
    var end = to ?? DateOnly.FromDateTime(DateTime.Today);
    if (end < start || end.DayNumber - start.DayNumber > 92)
        return Results.BadRequest(new { message = "بازه گزارش باید معتبر و حداکثر ۹۳ روز باشد." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var totals = db.CreateCommand();
    totals.CommandText = """
      WITH s AS (SELECT id,total_toman FROM sales WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day')),
      r AS (SELECT returned_value_toman FROM sales_returns WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day'))
      SELECT (SELECT COUNT(*) FROM s), COALESCE((SELECT SUM(total_toman) FROM s),0)-COALESCE((SELECT SUM(returned_value_toman) FROM r),0),
      COALESCE((SELECT SUM(amount_toman) FROM expenses WHERE date(created_at)>=date($f) AND date(created_at)<date($t,'+1 day')),0),
      COALESCE((SELECT SUM(returned_value_toman) FROM r),0)
      """;
    totals.Parameters.AddWithValue("$f", start.ToString("yyyy-MM-dd")); totals.Parameters.AddWithValue("$t", end.ToString("yyyy-MM-dd"));
    long count, sales, expenses, returns;
    await using (var rr = await totals.ExecuteReaderAsync()) { await rr.ReadAsync(); count=rr.GetInt64(0); sales=rr.GetInt64(1); expenses=rr.GetInt64(2); returns=rr.GetInt64(3); }
    await using var daily = db.CreateCommand();
    daily.CommandText = """
      SELECT date(s.created_at),COUNT(*),COALESCE(SUM(s.total_toman),0)-COALESCE((SELECT SUM(r.returned_value_toman) FROM sales_returns r WHERE date(r.created_at)=date(s.created_at)),0)
      FROM sales s WHERE date(s.created_at)>=date($f) AND date(s.created_at)<date($t,'+1 day') GROUP BY date(s.created_at) ORDER BY date(s.created_at)
      """;
    daily.Parameters.AddWithValue("$f", start.ToString("yyyy-MM-dd")); daily.Parameters.AddWithValue("$t", end.ToString("yyyy-MM-dd"));
    var days = new List<object>(); await using (var dr=await daily.ExecuteReaderAsync()) while(await dr.ReadAsync()) days.Add(new { date=dr.GetString(0), invoices=dr.GetInt64(1), netSalesToman=dr.GetInt64(2) });
    await using var top = db.CreateCommand();
    top.CommandText = """
      SELECT product_name_snapshot,COALESCE(color_snapshot,''),COALESCE(size_snapshot,''),SUM(quantity) AS qty,SUM(line_total_toman) AS revenue
      FROM sale_lines sl JOIN sales s ON s.id=sl.sale_id WHERE date(s.created_at)>=date($f) AND date(s.created_at)<date($t,'+1 day')
      GROUP BY product_name_snapshot,color_snapshot,size_snapshot ORDER BY qty DESC,revenue DESC LIMIT 10
      """;
    top.Parameters.AddWithValue("$f", start.ToString("yyyy-MM-dd")); top.Parameters.AddWithValue("$t", end.ToString("yyyy-MM-dd"));
    var products = new List<object>(); await using (var tr=await top.ExecuteReaderAsync()) while(await tr.ReadAsync()) products.Add(new { name=tr.GetString(0), color=tr.GetString(1), size=tr.GetString(2), quantity=tr.GetInt64(3), revenueToman=tr.GetInt64(4) });
    return Results.Ok(new { from=start.ToString("yyyy-MM-dd"), to=end.ToString("yyyy-MM-dd"), salesCount=count, netSalesToman=sales, expensesToman=expenses, returnsToman=returns, days, topProducts=products });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/low-stock", async (ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT p.name,COALESCE(v.size,''),COALESCE(v.color,''),v.stock_quantity,v.min_stock_quantity FROM variants v JOIN products p ON p.id=v.product_id WHERE v.is_active=1 AND v.stock_quantity<=v.min_stock_quantity ORDER BY v.stock_quantity,p.name LIMIT 100";
    var items = new List<object>(); await using var r=await cmd.ExecuteReaderAsync();
    while(await r.ReadAsync()) items.Add(new { name=r.GetString(0), size=r.GetString(1), color=r.GetString(2), stock=r.GetInt32(3), minimum=r.GetInt32(4) });
    return Results.Ok(items);
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Stage 25: persistent manager notification center and per-account preferences.
static string ManagerKey(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.Identity?.Name ?? "manager";
static (string category, string severity, string title) ClassifyManagerEvent(string action)
{
    if (action.StartsWith("sale.") || action.StartsWith("sales_return."))
        return ("sales", action == "sale.cancelled" ? "high" : "normal", action switch { "sale.created" => "ثبت فروش جدید", "sale.cancelled" => "لغو فاکتور فروش", "sales_return.created" => "ثبت مرجوعی", _ => "رویداد فروش" });
    if (action.StartsWith("inventory.") || action.StartsWith("purchase."))
        return ("inventory", action == "inventory.adjusted" ? "high" : "normal", action switch { "inventory.adjusted" => "اصلاح موجودی", "purchase.created" => "ثبت رسید خرید", _ => "رویداد انبار" });
    if (action.StartsWith("expense.")) return ("finance", "normal", "ثبت هزینه جدید");
    if (action.Contains("login_failed") || action.Contains("revoked") || action.Contains("security"))
        return ("security", "high", action.Contains("login_failed") ? "تلاش ناموفق ورود مدیر" : "رویداد امنیتی");
    if (action.StartsWith("manager_device.") || action.StartsWith("manager_pwa."))
        return ("security", "normal", action switch { "manager_device.paired" => "جفت‌سازی دستگاه مدیر", "manager_device.revoked" => "لغو دسترسی دستگاه", "manager_pwa.login_success" => "ورود موفق مدیر", _ => "رویداد پنل مدیریت" });
    return ("system", "normal", "رویداد ثبت‌شده در فروشگاه");
}

app.MapGet("/api/manager/notification-settings", async (ClaimsPrincipal user) =>
{
    var managerId = ManagerKey(user);
    string[] categories = ["sales", "inventory", "finance", "security", "system"];
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    foreach (var category in categories)
    {
        await using var seed = db.CreateCommand();
        seed.CommandText = "INSERT OR IGNORE INTO manager_notification_preferences(manager_user_id,category,enabled,minimum_severity) VALUES($u,$c,1,'normal')";
        seed.Parameters.AddWithValue("$u", managerId); seed.Parameters.AddWithValue("$c", category); await seed.ExecuteNonQueryAsync();
    }
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT category,enabled,minimum_severity FROM manager_notification_preferences WHERE manager_user_id=$u ORDER BY category";
    cmd.Parameters.AddWithValue("$u", managerId);
    var rows = new List<object>(); await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) rows.Add(new { category=r.GetString(0), enabled=r.GetInt32(1)==1, minimumSeverity=r.GetString(2) });
    return Results.Ok(rows);
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/notification-settings", async (NotificationPreferenceRequest request, ClaimsPrincipal user) =>
{
    string[] allowed = ["sales", "inventory", "finance", "security", "system"];
    if (!allowed.Contains(request.Category, StringComparer.Ordinal) || request.MinimumSeverity is not ("low" or "normal" or "high"))
        return Results.BadRequest(new { message = "تنظیم اعلان نامعتبر است." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO manager_notification_preferences(manager_user_id,category,enabled,minimum_severity) VALUES($u,$c,$e,$s) ON CONFLICT(manager_user_id,category) DO UPDATE SET enabled=excluded.enabled,minimum_severity=excluded.minimum_severity";
    cmd.Parameters.AddWithValue("$u", ManagerKey(user)); cmd.Parameters.AddWithValue("$c", request.Category);
    cmd.Parameters.AddWithValue("$e", request.Enabled ? 1 : 0); cmd.Parameters.AddWithValue("$s", request.MinimumSeverity);
    await cmd.ExecuteNonQueryAsync();
    return Results.Ok(new { status="saved", category=request.Category });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Stage 26: quiet hours and manager's daily digest schedule.
app.MapGet("/api/manager/notification-schedule", async (ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    var managerId = ManagerKey(user);
    await using (var seed = db.CreateCommand())
    {
        seed.CommandText = "INSERT OR IGNORE INTO manager_notification_schedule(manager_user_id,updated_at) VALUES($u,$n)";
        seed.Parameters.AddWithValue("$u", managerId); seed.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); await seed.ExecuteNonQueryAsync();
    }
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT quiet_start,quiet_end,daily_digest_enabled,digest_time FROM manager_notification_schedule WHERE manager_user_id=$u";
    cmd.Parameters.AddWithValue("$u", managerId);
    await using var r = await cmd.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return Results.NotFound();
    return Results.Ok(new { quietStart=r.GetString(0), quietEnd=r.GetString(1), dailyDigestEnabled=r.GetInt32(2)==1, digestTime=r.GetString(3) });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/notification-schedule", async (NotificationScheduleRequest request, ClaimsPrincipal user) =>
{
    static bool ValidTime(string value) => TimeOnly.TryParseExact(value, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    if (!ValidTime(request.QuietStart) || !ValidTime(request.QuietEnd) || !ValidTime(request.DigestTime))
        return Results.BadRequest(new { message="ساعت باید با قالب ۲۴ساعته ساعت:دقیقه وارد شود." });
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO manager_notification_schedule(manager_user_id,quiet_start,quiet_end,daily_digest_enabled,digest_time,updated_at) VALUES($u,$s,$e,$d,$t,$n) ON CONFLICT(manager_user_id) DO UPDATE SET quiet_start=excluded.quiet_start,quiet_end=excluded.quiet_end,daily_digest_enabled=excluded.daily_digest_enabled,digest_time=excluded.digest_time,updated_at=excluded.updated_at";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user)); cmd.Parameters.AddWithValue("$s",request.QuietStart); cmd.Parameters.AddWithValue("$e",request.QuietEnd);
    cmd.Parameters.AddWithValue("$d",request.DailyDigestEnabled?1:0); cmd.Parameters.AddWithValue("$t",request.DigestTime); cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));
    await cmd.ExecuteNonQueryAsync(); return Results.Ok(new { status="saved" });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/notification-digest", async (ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    var managerId=ManagerKey(user); var since=DateTimeOffset.UtcNow.AddHours(-24).ToString("O");
    await using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT COUNT(*),SUM(CASE WHEN severity='high' THEN 1 ELSE 0 END),SUM(CASE WHEN category='sales' THEN 1 ELSE 0 END),SUM(CASE WHEN category='inventory' THEN 1 ELSE 0 END),SUM(CASE WHEN category='finance' THEN 1 ELSE 0 END) FROM manager_notifications WHERE created_at >= $since";
    cmd.Parameters.AddWithValue("$since",since); await using var r=await cmd.ExecuteReaderAsync(); await r.ReadAsync();
    var total=r.GetInt64(0); var urgent=r.IsDBNull(1)?0:r.GetInt64(1); var sales=r.IsDBNull(2)?0:r.GetInt64(2); var inventory=r.IsDBNull(3)?0:r.GetInt64(3); var finance=r.IsDBNull(4)?0:r.GetInt64(4);
    await using var unread=db.CreateCommand(); unread.CommandText="SELECT COUNT(*) FROM manager_notifications n LEFT JOIN manager_notification_reads x ON x.notification_id=n.id AND x.manager_user_id=$u WHERE x.notification_id IS NULL AND n.created_at >= $since"; unread.Parameters.AddWithValue("$u",managerId); unread.Parameters.AddWithValue("$since",since);
    return Results.Ok(new { periodHours=24,total,urgent,sales,inventory,finance,unread=Convert.ToInt64(await unread.ExecuteScalarAsync()),generatedAt=DateTimeOffset.UtcNow.ToString("O") });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Stage 27: authenticated Web Push subscription lifecycle. Sending is deliberately gated
// until a VAPID sender/relay is provisioned; subscription material is encrypted at rest.
static byte[]? PushStorageKey()
{
    var value=Environment.GetEnvironmentVariable("TIYA_PUSH_STORAGE_KEY");
    if (string.IsNullOrWhiteSpace(value)) return null;
    try { var key=Convert.FromHexString(value); return key.Length==32?key:null; } catch { return null; }
}
static string? PushPublicKey()
{
    var value=Environment.GetEnvironmentVariable("TIYA_VAPID_PUBLIC_KEY")?.Trim();
    if (string.IsNullOrWhiteSpace(value)) return null;
    try { var bytes=Convert.FromBase64String(value.Replace('-','+').Replace('_','/')+new string('=',(4-value.Length%4)%4)); return bytes.Length==65?value:null; } catch { return null; }
}
static string EncryptPushPayload(string plaintext, byte[] key)
{
    var nonce=RandomNumberGenerator.GetBytes(12); var cipher=new byte[Encoding.UTF8.GetByteCount(plaintext)]; var tag=new byte[16];
    using var aes=new AesGcm(key,16); aes.Encrypt(nonce,Encoding.UTF8.GetBytes(plaintext),cipher,tag);
    return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
}
app.MapGet("/api/manager/push/config", (ClaimsPrincipal user) =>
{
    var key=PushPublicKey(); var storage=PushStorageKey();
    return Results.Ok(new { supported=true, configured=key is not null && storage is not null,
        publicKey=key, reason=key is null?"VAPID public key تنظیم نشده است.":storage is null?"کلید رمزنگاری ذخیره‌سازی Push تنظیم نشده است.":null });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/push/subscriptions", async (ClaimsPrincipal user) =>
{
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd=db.CreateCommand(); cmd.CommandText="SELECT COUNT(*),MAX(last_seen_at) FROM manager_push_subscriptions WHERE manager_user_id=$u AND revoked_at IS NULL";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user)); await using var r=await cmd.ExecuteReaderAsync(); await r.ReadAsync();
    return Results.Ok(new { activeCount=r.GetInt64(0), lastSeen=r.IsDBNull(1)?null:r.GetString(1) });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/push/outbox", async (ClaimsPrincipal user) =>
{
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT state,COUNT(*) FROM manager_push_outbox WHERE manager_user_id=$u GROUP BY state";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user));
    var counts=new Dictionary<string,long>(StringComparer.Ordinal);
    await using var r=await cmd.ExecuteReaderAsync(); while(await r.ReadAsync()) counts[r.GetString(0)]=r.GetInt64(1);
    return Results.Ok(new { configured=PushSenderConfiguration.IsConfigured, counts });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

// Stage 29: manager-scoped delivery diagnostics; payloads and subscription endpoints are never exposed.
app.MapGet("/api/manager/push/diagnostics", async (ClaimsPrincipal user) =>
{
    var managerId=ManagerKey(user);
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd=db.CreateCommand();
    cmd.CommandText="""
      SELECT state,COUNT(*),MIN(CASE WHEN state='pending' THEN next_attempt_at END),
             MAX(CASE WHEN state='sent' THEN sent_at END)
      FROM manager_push_outbox WHERE manager_user_id=$u GROUP BY state
      """;
    cmd.Parameters.AddWithValue("$u",managerId);
    var counts=new Dictionary<string,long>(StringComparer.Ordinal); string? nextPending=null; string? lastSent=null;
    await using(var r=await cmd.ExecuteReaderAsync()) while(await r.ReadAsync())
    {
        counts[r.GetString(0)]=r.GetInt64(1);
        if(!r.IsDBNull(2)) nextPending=r.GetString(2);
        if(!r.IsDBNull(3)) lastSent=r.GetString(3);
    }
    await using var subs=db.CreateCommand(); subs.CommandText="SELECT COUNT(*) FROM manager_push_subscriptions WHERE manager_user_id=$u AND revoked_at IS NULL"; subs.Parameters.AddWithValue("$u",managerId);
    var activeSubscriptions=Convert.ToInt64(await subs.ExecuteScalarAsync());
    return Results.Ok(new { configured=PushSenderConfiguration.IsConfigured, activeSubscriptions, counts, nextPendingAt=nextPending, lastSentAt=lastSent });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/push/outbox/items", async (string? state, int? limit, ClaimsPrincipal user) =>
{
    var allowed=new[] { "pending", "processing", "sent", "dead" };
    if(!string.IsNullOrWhiteSpace(state) && !allowed.Contains(state,StringComparer.Ordinal)) return Results.BadRequest(new { message="وضعیت صف معتبر نیست." });
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync(); await using var cmd=db.CreateCommand();
    cmd.CommandText="""
      SELECT id,notification_id,state,attempts,next_attempt_at,created_at,sent_at,last_error
      FROM manager_push_outbox WHERE manager_user_id=$u AND ($s IS NULL OR state=$s)
      ORDER BY CASE state WHEN 'dead' THEN 0 WHEN 'pending' THEN 1 WHEN 'processing' THEN 2 ELSE 3 END,id DESC LIMIT $lim
      """;
    cmd.Parameters.AddWithValue("$u",ManagerKey(user)); cmd.Parameters.AddWithValue("$s",(object?)state??DBNull.Value); cmd.Parameters.AddWithValue("$lim",Math.Clamp(limit??30,1,100));
    var rows=new List<object>(); await using(var r=await cmd.ExecuteReaderAsync()) while(await r.ReadAsync()) rows.Add(new { id=r.GetInt64(0),notificationId=r.GetInt64(1),state=r.GetString(2),attempts=r.GetInt32(3),nextAttemptAt=r.GetString(4),createdAt=r.GetString(5),sentAt=r.IsDBNull(6)?null:r.GetString(6),lastError=r.IsDBNull(7)?null:r.GetString(7) });
    return Results.Ok(new { items=rows });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/push/outbox/{id:long}/retry", async (long id, ClaimsPrincipal user) =>
{
    if(id<=0) return Results.BadRequest();
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync(); await using var cmd=db.CreateCommand();
    cmd.CommandText="UPDATE manager_push_outbox SET state='pending',attempts=0,next_attempt_at=$n,last_error=NULL,sent_at=NULL WHERE id=$id AND manager_user_id=$u AND state='dead'";
    cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$id",id); cmd.Parameters.AddWithValue("$u",ManagerKey(user));
    var changed=await cmd.ExecuteNonQueryAsync();
    return changed==1?Results.Ok(new { status="queued",id }):Results.NotFound(new { message="مورد ناموفق پیدا نشد یا قبلاً دوباره در صف قرار گرفته است." });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/push/subscribe", async (PushSubscriptionRequest request, ClaimsPrincipal user) =>
{
    var key=PushStorageKey(); var publicKey=PushPublicKey();
    if(key is null || publicKey is null) return Results.Conflict(new { message="زیرساخت Push هنوز پیکربندی نشده است." });
    if(string.IsNullOrWhiteSpace(request.Endpoint) || request.Endpoint.Length>2048 ||
       !Uri.TryCreate(request.Endpoint,UriKind.Absolute,out var endpoint) || endpoint.Scheme!="https" ||
       string.IsNullOrWhiteSpace(request.Keys?.P256dh) || request.Keys.P256dh.Length>256 ||
       string.IsNullOrWhiteSpace(request.Keys?.Auth) || request.Keys.Auth.Length>128)
        return Results.BadRequest(new { message="اشتراک Push معتبر نیست." });
    if(request.ExpirationTime is not null && request.ExpirationTime<0) return Results.BadRequest();
    var endpointHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Endpoint)));
    var payload=System.Text.Json.JsonSerializer.Serialize(new { endpoint=request.Endpoint, expirationTime=request.ExpirationTime, keys=request.Keys });
    var encrypted=EncryptPushPayload(payload,key); var now=DateTimeOffset.UtcNow.ToString("O");
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync(); await using var cmd=db.CreateCommand();
    cmd.CommandText="INSERT INTO manager_push_subscriptions(manager_user_id,endpoint_hash,encrypted_payload,created_at,last_seen_at,revoked_at) VALUES($u,$h,$p,$n,$n,NULL) ON CONFLICT(endpoint_hash) DO UPDATE SET manager_user_id=excluded.manager_user_id,encrypted_payload=excluded.encrypted_payload,last_seen_at=excluded.last_seen_at,revoked_at=NULL";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user));cmd.Parameters.AddWithValue("$h",endpointHash);cmd.Parameters.AddWithValue("$p",encrypted);cmd.Parameters.AddWithValue("$n",now);await cmd.ExecuteNonQueryAsync();
    return Results.Ok(new { status="subscribed" });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/push/unsubscribe", async (PushUnsubscribeRequest request, ClaimsPrincipal user) =>
{
    if(string.IsNullOrWhiteSpace(request.Endpoint)||request.Endpoint.Length>2048||!Uri.TryCreate(request.Endpoint,UriKind.Absolute,out var endpoint)||endpoint.Scheme!="https") return Results.BadRequest();
    var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Endpoint)));
    await using var db=new SqliteConnection(connectionString);await db.OpenAsync();await using var cmd=db.CreateCommand();
    cmd.CommandText="UPDATE manager_push_subscriptions SET revoked_at=$n WHERE endpoint_hash=$h AND manager_user_id=$u AND revoked_at IS NULL";
    cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));cmd.Parameters.AddWithValue("$h",hash);cmd.Parameters.AddWithValue("$u",ManagerKey(user));var count=await cmd.ExecuteNonQueryAsync();
    return Results.Ok(new { status="unsubscribed",count });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapGet("/api/manager/notifications", async (bool? unreadOnly, int? limit, ClaimsPrincipal user) =>
{
    var managerId = ManagerKey(user);
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    // Convert new audit rows once; source_audit_id makes synchronization idempotent.
    await using (var source = db.CreateCommand())
    {
        source.CommandText = "SELECT id,actor,action,entity_type,entity_id,created_at FROM audit_log WHERE id NOT IN (SELECT source_audit_id FROM manager_notifications) ORDER BY id LIMIT 250";
        var pending = new List<(long id,string actor,string action,string entity,string? entityId,string created)>();
        await using (var sr = await source.ExecuteReaderAsync()) while (await sr.ReadAsync()) pending.Add((sr.GetInt64(0),sr.GetString(1),sr.GetString(2),sr.GetString(3),sr.IsDBNull(4)?null:sr.GetString(4),sr.GetString(5)));
        foreach (var item in pending)
        {
            var mapped = ClassifyManagerEvent(item.action);
            await using var insert = db.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO manager_notifications(source_audit_id,category,severity,title,actor,entity_type,entity_id,created_at) VALUES($id,$c,$s,$t,$a,$e,$ei,$d)";
            insert.Parameters.AddWithValue("$id",item.id); insert.Parameters.AddWithValue("$c",mapped.category); insert.Parameters.AddWithValue("$s",mapped.severity); insert.Parameters.AddWithValue("$t",mapped.title); insert.Parameters.AddWithValue("$a",item.actor); insert.Parameters.AddWithValue("$e",item.entity); insert.Parameters.AddWithValue("$ei",(object?)item.entityId ?? DBNull.Value); insert.Parameters.AddWithValue("$d",item.created); await insert.ExecuteNonQueryAsync();
        }
    }
    await using var cmd = db.CreateCommand();
    cmd.CommandText = """
      SELECT n.id,n.category,n.severity,n.title,n.actor,n.entity_type,n.entity_id,n.created_at,
             CASE WHEN r.notification_id IS NULL THEN 0 ELSE 1 END
      FROM manager_notifications n
      LEFT JOIN manager_notification_reads r ON r.notification_id=n.id AND r.manager_user_id=$u
      LEFT JOIN manager_notification_preferences p ON p.manager_user_id=$u AND p.category=n.category
      WHERE COALESCE(p.enabled,1)=1
        AND (CASE n.severity WHEN 'high' THEN 3 WHEN 'normal' THEN 2 ELSE 1 END) >=
            (CASE COALESCE(p.minimum_severity,'normal') WHEN 'high' THEN 3 WHEN 'normal' THEN 2 ELSE 1 END)
        AND ($unread=0 OR r.notification_id IS NULL)
      ORDER BY n.id DESC LIMIT $lim
      """;
    cmd.Parameters.AddWithValue("$u",managerId); cmd.Parameters.AddWithValue("$unread",unreadOnly==true?1:0); cmd.Parameters.AddWithValue("$lim",Math.Clamp(limit ?? 50,1,100));
    var rows = new List<object>(); await using (var r = await cmd.ExecuteReaderAsync())
        while(await r.ReadAsync()) rows.Add(new { id=r.GetInt64(0),category=r.GetString(1),severity=r.GetString(2),title=r.GetString(3),actor=r.GetString(4),entityType=r.GetString(5),entityId=r.IsDBNull(6)?null:r.GetString(6),createdAt=r.GetString(7),isRead=r.GetInt32(8)==1 });
    await using var count = db.CreateCommand();
    count.CommandText = "SELECT COUNT(*) FROM manager_notifications n LEFT JOIN manager_notification_reads r ON r.notification_id=n.id AND r.manager_user_id=$u WHERE r.notification_id IS NULL";
    count.Parameters.AddWithValue("$u",managerId); var unreadCount=Convert.ToInt64(await count.ExecuteScalarAsync());
    return Results.Ok(new { items=rows, unreadCount });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/notifications/{id:long}/read", async (long id, ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT OR IGNORE INTO manager_notification_reads(notification_id,manager_user_id,read_at) SELECT id,$u,$n FROM manager_notifications WHERE id=$id";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user)); cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$id",id);
    await cmd.ExecuteNonQueryAsync();
    await using var exists = db.CreateCommand(); exists.CommandText = "SELECT COUNT(*) FROM manager_notifications WHERE id=$id"; exists.Parameters.AddWithValue("$id",id);
    return Convert.ToInt64(await exists.ExecuteScalarAsync())==0?Results.NotFound():Results.Ok(new { status="read", id });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

app.MapPost("/api/manager/notifications/read-all", async (ClaimsPrincipal user) =>
{
    await using var db = new SqliteConnection(connectionString); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT OR IGNORE INTO manager_notification_reads(notification_id,manager_user_id,read_at) SELECT n.id,$u,$n FROM manager_notifications n WHERE NOT EXISTS(SELECT 1 FROM manager_notification_reads r WHERE r.notification_id=n.id AND r.manager_user_id=$u)";
    cmd.Parameters.AddWithValue("$u",ManagerKey(user)); cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));
    var count=await cmd.ExecuteNonQueryAsync(); return Results.Ok(new { status="read_all", count });
}).RequireAuthorization(policy => policy.RequireRole("manager"));

var apiUrl = Environment.GetEnvironmentVariable("TIYA_API_URL") ?? "http://127.0.0.1:5187";
if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var apiUri) ||
    !(System.Net.IPAddress.TryParse(apiUri.Host, out var bindAddress) && System.Net.IPAddress.IsLoopback(bindAddress)) &&
    !string.Equals(apiUri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("TIYA_API_URL must bind only to a loopback address (127.0.0.1, ::1, or localhost).");
if (apiUri.Scheme is not ("http" or "https"))
    throw new InvalidOperationException("TIYA_API_URL must use HTTP or HTTPS.");
if (requireHttpsCookies && !string.Equals(apiUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("TIYA_REQUIRE_HTTPS=1 requires TIYA_API_URL to use https://; secure cookies will not be issued over HTTP.");
app.Run(apiUrl);

static async Task<string> StoreWebAuthnChallengeAsync(SqliteConnection db, string managerId, string ceremony, string optionsJson, TimeSpan lifetime)
{
    var challenge=ExtractWebAuthnChallenge(optionsJson); var hash=SHA256.HashData(challenge); var now=DateTimeOffset.UtcNow; var id=Guid.NewGuid().ToString("N");
    await using(var cleanup=db.CreateCommand()) { cleanup.CommandText="DELETE FROM manager_webauthn_challenges WHERE expires_at<$n OR consumed_at IS NOT NULL"; cleanup.Parameters.AddWithValue("$n",now.ToString("O")); await cleanup.ExecuteNonQueryAsync(); }
    await using var cmd=db.CreateCommand(); cmd.CommandText="INSERT INTO manager_webauthn_challenges(id,manager_user_id,ceremony,challenge_hash,options_json,created_at,expires_at) VALUES($id,$u,$c,$h,$o,$n,$e)";
    cmd.Parameters.AddWithValue("$id",id); cmd.Parameters.AddWithValue("$u",managerId); cmd.Parameters.AddWithValue("$c",ceremony); cmd.Parameters.AddWithValue("$h",hash); cmd.Parameters.AddWithValue("$o",optionsJson); cmd.Parameters.AddWithValue("$n",now.ToString("O")); cmd.Parameters.AddWithValue("$e",now.Add(lifetime).ToString("O")); await cmd.ExecuteNonQueryAsync(); return id;
}
static async Task<(string optionsJson, byte[] challengeHash)?> ConsumeWebAuthnChallengeAsync(SqliteConnection db,string id,string managerId,string ceremony)
{
    await using var tx=await db.BeginTransactionAsync(); string? options=null; byte[]? storedHash=null; var now=DateTimeOffset.UtcNow.ToString("O");
    await using(var read=db.CreateCommand()) { read.Transaction=(SqliteTransaction)tx; read.CommandText="SELECT options_json,challenge_hash FROM manager_webauthn_challenges WHERE id=$id AND manager_user_id=$u AND ceremony=$c AND consumed_at IS NULL AND expires_at>$n"; read.Parameters.AddWithValue("$id",id); read.Parameters.AddWithValue("$u",managerId); read.Parameters.AddWithValue("$c",ceremony); read.Parameters.AddWithValue("$n",now); await using var r=await read.ExecuteReaderAsync(); if(await r.ReadAsync()){options=r.GetString(0);storedHash=(byte[])r[1];} }
    if(options is null || storedHash is null) { await tx.RollbackAsync(); return null; }
    byte[] actual; try { actual=SHA256.HashData(ExtractWebAuthnChallenge(options)); } catch { await tx.RollbackAsync(); return null; }
    if(!CryptographicOperations.FixedTimeEquals(actual,storedHash)) { await tx.RollbackAsync(); return null; }
    await using(var consume=db.CreateCommand()) { consume.Transaction=(SqliteTransaction)tx; consume.CommandText="UPDATE manager_webauthn_challenges SET consumed_at=$n WHERE id=$id AND consumed_at IS NULL AND expires_at>$n"; consume.Parameters.AddWithValue("$n",now); consume.Parameters.AddWithValue("$id",id); if(await consume.ExecuteNonQueryAsync()!=1){await tx.RollbackAsync();return null;} }
    await tx.CommitAsync(); return (options,storedHash);
}
static byte[] ExtractWebAuthnChallenge(string json)
{
    using var doc=JsonDocument.Parse(json); var encoded=doc.RootElement.GetProperty("challenge").GetString() ?? throw new FormatException("Missing challenge");
    var value=encoded.Replace('-','+').Replace('_','/'); value+=new string('=',(4-value.Length%4)%4); return Convert.FromBase64String(value);
}

static async Task<string?> ResolveManagerIdAsync(string connectionString, string username)
{
    await using var db=new SqliteConnection(connectionString); await db.OpenAsync(); await using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT id FROM app_users WHERE username=$u COLLATE NOCASE AND role='manager' AND is_active=1"; cmd.Parameters.AddWithValue("$u",username);
    var value=await cmd.ExecuteScalarAsync(); return value is null || value is DBNull ? null : Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture);
}
static async Task<bool> SyncRelayDeviceAsync(string? relayOrigin, byte[]? secret, string managerId, long deviceId, bool active, long revision)
{
    if (string.IsNullOrWhiteSpace(relayOrigin) || secret is null || revision < 1) return false;
    var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    var signed=FormattableString.Invariant($"{managerId}|{deviceId}|{(active?1:0)}|{revision}|{issuedAt}|{nonce}");
    var signature=Convert.ToHexString(HMACSHA256.HashData(secret,Encoding.UTF8.GetBytes(signed)));
    try
    {
        using var client=new HttpClient { Timeout=TimeSpan.FromSeconds(4) };
        var syncOrigin=relayOrigin.TrimEnd('/').Replace("wss://","https://",StringComparison.OrdinalIgnoreCase).Replace("ws://","http://",StringComparison.OrdinalIgnoreCase);
        using var request=new HttpRequestMessage(HttpMethod.Post,syncOrigin+"/internal/devices/sync");
        request.Headers.Add("X-TIYA-Device-Signature",signature);
        request.Content=System.Net.Http.Json.JsonContent.Create(new { managerId, deviceId, active, revision, issuedAt, nonce });
        using var response=await client.SendAsync(request); return response.IsSuccessStatusCode;
    }
    catch { return false; }
}

static async Task<bool> SyncCentralPasskeyAsync(string? relayOrigin, byte[]? secret, string managerId, string username, byte[] credentialId, byte[] publicKey, byte[] userHandle, uint signCount, bool active=true)
{
    if (string.IsNullOrWhiteSpace(relayOrigin) || secret is null) return false;
    var id=Convert.ToBase64String(credentialId); var pk=Convert.ToBase64String(publicKey); var uh=Convert.ToBase64String(userHandle); var issuedAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    var canonical=FormattableString.Invariant($"{managerId}|{username}|{id}|{pk}|{uh}|{signCount}|{(active?1:0)}|{issuedAt}|{nonce}"); var signature=Convert.ToHexString(HMACSHA256.HashData(secret,Encoding.UTF8.GetBytes(canonical)));
    try { using var client=new HttpClient { Timeout=TimeSpan.FromSeconds(5) }; var origin=relayOrigin.TrimEnd('/').Replace("wss://","https://",StringComparison.OrdinalIgnoreCase).Replace("ws://","http://",StringComparison.OrdinalIgnoreCase); using var req=new HttpRequestMessage(HttpMethod.Post,origin+"/internal/passkeys/sync"); req.Headers.Add("X-TIYA-Passkey-Signature",signature); req.Content=System.Net.Http.Json.JsonContent.Create(new { managerId,username,credentialId=id,publicKey=pk,userHandle=uh,signCount,active,issuedAt,nonce }); using var response=await client.SendAsync(req); return response.IsSuccessStatusCode; } catch { return false; }
}

static bool VerifyPassword(string password, string encoded)
{
    try { var p = encoded.Split('$'); if (p.Length != 4 || p[0] != "pbkdf2-sha256") return false;
        var salt = Convert.FromBase64String(p[2]); var expected = Convert.FromBase64String(p[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, int.Parse(p[1]), HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    } catch { return false; }
}
static string Base64UrlEncode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
record StoreSettingsSyncRequest(long ExpectedRevision, string StoreName, string ReceiptTitle, string CurrencyDisplay, int LowStockThreshold, bool CashEnabled, bool CardEnabled, bool DebtEnabled);
record LoginRequest(string Username, string Password);
record PasskeyRegistrationRequest(string ChallengeId, AuthenticatorAttestationRawResponse Response, string? FriendlyName);
record PasskeyAuthOptionsRequest(string Username);
record PasskeyAuthenticationRequest(string ChallengeId, string ManagerId, AuthenticatorAssertionRawResponse Response);
record PairDeviceRequest(string Code, string DeviceName);

record NotificationPreferenceRequest(string Category, bool Enabled, string MinimumSeverity);
record NotificationScheduleRequest(string QuietStart, string QuietEnd, bool DailyDigestEnabled, string DigestTime);
record PushSubscriptionKeys(string P256dh, string Auth);
record PushSubscriptionRequest(string Endpoint, long? ExpirationTime, PushSubscriptionKeys Keys);
record PushUnsubscribeRequest(string Endpoint);


sealed record RelayTicketRequest(string AgentId);
sealed record RelayTicketPayload(string ManagerId, string DeviceId, string AgentId, long ExpiresAt, string Nonce);
