using System.Collections.Concurrent;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fido2NetLib;
using Fido2NetLib.Objects;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 2_200_000);
builder.Services.AddSingleton<RelayRegistry>();
builder.Services.AddSingleton<RelayAudit>();
builder.Services.AddSingleton<TicketReplayStore>();
builder.Services.AddSingleton<DeviceAuthorizationStore>();
builder.Services.AddSingleton<CentralPasskeyStore>();
builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("central-login", limiter => { limiter.PermitLimit = 5; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; }));
var identityEnabled = string.Equals(Environment.GetEnvironmentVariable("TIYA_CENTRAL_IDENTITY_ENABLED"), "1", StringComparison.Ordinal);
var identityRpId = Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_RP_ID")?.Trim().ToLowerInvariant() ?? "";
var identityOrigins = (Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_ORIGINS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (identityEnabled) { if (identityRpId.Length is < 1 or > 253 || Uri.CheckHostName(identityRpId) != UriHostNameType.Dns || identityRpId.EndsWith(".", StringComparison.Ordinal) || identityOrigins.Length == 0) throw new InvalidOperationException("Central identity requires a valid RP ID and HTTPS origins."); foreach (var item in identityOrigins) { if (!Uri.TryCreate(item, UriKind.Absolute, out var u) || u.Scheme != "https" || u.AbsolutePath != "/" || !string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment) || !(u.Host.Equals(identityRpId, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + identityRpId, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Invalid central WebAuthn origin."); } }
builder.Services.AddFido2(o => { o.RPID = identityEnabled ? identityRpId : "localhost"; o.RPName = "TIYA POS Central Identity"; o.Origins = new HashSet<string>(identityEnabled ? identityOrigins : new[] { "https://localhost" }, StringComparer.Ordinal); });
var app = builder.Build();

var credentials = RelayCredentials.Load();
var ticketSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_TICKET_SECRET")?.Trim() ?? "";
byte[] ticketSecret;
try { ticketSecret = Convert.FromHexString(ticketSecretText); }
catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_TICKET_SECRET must be 64 hexadecimal characters."); }
if (ticketSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_TICKET_SECRET must be exactly 256 bits.");
var replayStore = app.Services.GetRequiredService<TicketReplayStore>();
await replayStore.InitializeAsync();
var deviceStore = app.Services.GetRequiredService<DeviceAuthorizationStore>();
await deviceStore.InitializeAsync();
var identityStore = app.Services.GetRequiredService<CentralPasskeyStore>(); await identityStore.InitializeAsync();
var deviceSyncSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_DEVICE_SYNC_SECRET")?.Trim() ?? "";
byte[] deviceSyncSecret;
try { deviceSyncSecret = Convert.FromHexString(deviceSyncSecretText); }
catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_DEVICE_SYNC_SECRET must be 64 hexadecimal characters."); }
if (deviceSyncSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_DEVICE_SYNC_SECRET must be exactly 256 bits.");
var passkeySyncSecretText = Environment.GetEnvironmentVariable("TIYA_RELAY_PASSKEY_SYNC_SECRET")?.Trim() ?? "";
byte[] passkeySyncSecret = Array.Empty<byte>();
if (identityEnabled) { try { passkeySyncSecret = Convert.FromHexString(passkeySyncSecretText); } catch (FormatException) { throw new InvalidOperationException("TIYA_RELAY_PASSKEY_SYNC_SECRET must be 64 hexadecimal characters."); } if (passkeySyncSecret.Length != 32) throw new InvalidOperationException("TIYA_RELAY_PASSKEY_SYNC_SECRET must be exactly 256 bits."); }
var managerAgentAllowlist = (Environment.GetEnvironmentVariable("TIYA_MANAGER_RELAY_AGENT_IDS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(SafeId).ToHashSet(StringComparer.Ordinal);
var managerOriginValues = (Environment.GetEnvironmentVariable("TIYA_MANAGER_PWA_ORIGINS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var managerOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var value in managerOriginValues)
{
    if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
        !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) ||
        !string.IsNullOrEmpty(origin.Fragment) || origin.AbsolutePath != "/" ||
        origin.GetLeftPart(UriPartial.Authority) != value.TrimEnd('/'))
        throw new InvalidOperationException("TIYA_MANAGER_PWA_ORIGINS must contain exact HTTPS origins only.");
    managerOrigins.Add(origin.GetLeftPart(UriPartial.Authority));
}

var controlSecrets = LoadAgentSecrets("TIYA_RELAY_CONTROL_SECRETS");
var powerSecrets = LoadAgentSecrets("TIYA_RELAY_POWER_SECRETS");
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Cache-Control"] = "no-store";
    if (!ctx.Request.IsHttps && !IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? IPAddress.None))
    { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsync("HTTPS_REQUIRED"); return; }
    await next();
});
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapPost("/internal/devices/sync", async (HttpContext ctx, DeviceSyncRequest request, DeviceAuthorizationStore store, RelayRegistry registry, RelayAudit audit) =>
{
    if (request.DeviceId <= 0 || string.IsNullOrEmpty(request.ManagerId) || request.ManagerId.Length is < 1 or > 64 || request.ManagerId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) || request.Revision <= 0 || request.IssuedAt <= 0 || string.IsNullOrEmpty(request.Nonce) || request.Nonce.Length is < 32 or > 64 || !request.Nonce.All(Uri.IsHexDigit)) return Results.BadRequest();
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    if (Math.Abs(now - request.IssuedAt) > 120_000) return Results.Unauthorized();
    var signed = FormattableString.Invariant($"{request.ManagerId}|{request.DeviceId}|{(request.Active ? 1 : 0)}|{request.Revision}|{request.IssuedAt}|{request.Nonce}");
    byte[] supplied; try { supplied = Convert.FromHexString(ctx.Request.Headers["X-TIYA-Device-Signature"].ToString()); } catch { return Results.Unauthorized(); }
    var expected = HMACSHA256.HashData(deviceSyncSecret, Encoding.UTF8.GetBytes(signed));
    if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(expected, supplied)) return Results.Unauthorized();
    var applied = await store.ApplyAsync(request.DeviceId, request.ManagerId, request.Active, request.Revision, request.Nonce, ctx.RequestAborted);
    if (!applied) return Results.Conflict(new { status = "stale_ignored" });
    if (!request.Active)
    {
        var closed = await registry.RevokeDeviceAsync(request.DeviceId, "device_revoked");
        await audit.WriteAsync("manager_device.sessions_revoked", request.DeviceId.ToString(), null, "closed=" + closed);
    }
    return Results.Ok(new { status = "applied" });
});

// Stage 46: central Passkey identity; remote power-on is intentionally disabled.
app.MapPost("/internal/passkeys/sync", async (HttpContext ctx, CentralPasskeySyncRequest request, CentralPasskeyStore store) =>
{
    if (!identityEnabled || request.ManagerId.Length is < 1 or > 64 || request.Username.Length is < 1 or > 120 || request.CredentialId.Length is < 16 or > 2048 || request.PublicKey.Length is < 16 or > 8192 || request.UserHandle.Length is < 1 or > 256 || request.IssuedAt <= 0 || request.Nonce.Length is < 32 or > 64 || !request.Nonce.All(Uri.IsHexDigit)) return Results.BadRequest();
    if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - request.IssuedAt) > 120_000) return Results.Unauthorized();
    var canonical = FormattableString.Invariant($"{request.ManagerId}|{request.Username}|{request.CredentialId}|{request.PublicKey}|{request.UserHandle}|{request.SignCount}|{(request.Active ? 1 : 0)}|{request.IssuedAt}|{request.Nonce}");
    byte[] supplied; try { supplied = Convert.FromHexString(ctx.Request.Headers["X-TIYA-Passkey-Signature"].ToString()); } catch { return Results.Unauthorized(); }
    var expected = HMACSHA256.HashData(passkeySyncSecret, Encoding.UTF8.GetBytes(canonical));
    if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected)) return Results.Unauthorized();
    byte[] id, key, handle; try { id = Convert.FromBase64String(request.CredentialId); key = Convert.FromBase64String(request.PublicKey); handle = Convert.FromBase64String(request.UserHandle); } catch { return Results.BadRequest(); }
    if (!await store.TryUseSyncNonceAsync(request.Nonce, ctx.RequestAborted)) return Results.Conflict();
    var applied = await store.UpsertAsync(request.ManagerId, request.Username, id, key, handle, request.SignCount, request.Active, ctx.RequestAborted);
    return applied ? Results.Ok(new { status = "synchronized" }) : Results.Conflict();
});

app.MapGet("/api/identity/status", () => Results.Ok(new { enabled = identityEnabled, service = "TIYA Central Identity", passkeyAuth = identityEnabled, remotePowerOn = false }));

app.MapPost("/api/identity/passkeys/auth/options", async (CentralPasskeyOptionsRequest request, IFido2 fido2, CentralPasskeyStore store, HttpContext ctx) =>
{
    if (!identityEnabled || string.IsNullOrWhiteSpace(request.Username) || request.Username.Length > 120 || request.DeviceId <= 0 || !SafeId(request.AgentId) || !managerAgentAllowlist.Contains(request.AgentId)) return Results.BadRequest();
    var managerId = await store.ResolveManagerAsync(request.Username.Trim(), ctx.RequestAborted);
    if (managerId is null) return Results.Unauthorized();
    var ids = await store.GetCredentialIdsAsync(managerId, ctx.RequestAborted);
    if (ids.Count == 0) return Results.Unauthorized();
    var options = fido2.GetAssertionOptions(new GetAssertionOptionsParams { AllowedCredentials = ids.Select(x => new PublicKeyCredentialDescriptor(x)).ToList(), UserVerification = UserVerificationRequirement.Required });
    var challengeId = await store.CreateChallengeAsync(managerId, request.DeviceId, request.AgentId, options.ToJson(), ctx.RequestAborted);
    return Results.Ok(new { challengeId, managerId, options });
}).RequireRateLimiting("central-login");

app.MapPost("/api/identity/passkeys/auth/complete", async (CentralPasskeyCompleteRequest request, IFido2 fido2, CentralPasskeyStore store, DeviceAuthorizationStore devices, HttpContext ctx) =>
{
    if (!identityEnabled || request.DeviceId <= 0 || !SafeId(request.AgentId) || !managerAgentAllowlist.Contains(request.AgentId) || string.IsNullOrWhiteSpace(request.ChallengeId) || string.IsNullOrWhiteSpace(request.ManagerId)) return Results.BadRequest();
    var challenge = await store.ConsumeChallengeAsync(request.ChallengeId, request.ManagerId, request.DeviceId, request.AgentId, ctx.RequestAborted);
    if (challenge is null) return Results.Unauthorized();
    var row = await store.FindCredentialAsync(request.ManagerId, request.Response.RawId, ctx.RequestAborted);
    if (row is null) return Results.Unauthorized();
    try
    {
        var owner = (IsUserHandleOwnerOfCredentialIdAsync)((args, ct) => Task.FromResult((args.UserHandle is null || args.UserHandle.Length == 0 || CryptographicOperations.FixedTimeEquals(args.UserHandle, row.UserHandle)) && CryptographicOperations.FixedTimeEquals(args.CredentialId, row.CredentialId)));
        var verified = await fido2.MakeAssertionAsync(new MakeAssertionParams { AssertionResponse = request.Response, OriginalOptions = AssertionOptions.FromJson(challenge), StoredPublicKey = row.PublicKey, StoredSignatureCounter = row.SignCount, IsUserHandleOwnerOfCredentialIdCallback = owner });
        await store.UpdateCounterAsync(row.CredentialId, verified.SignCount, ctx.RequestAborted);
        if (!await devices.IsActiveAsync(request.DeviceId.ToString(), request.ManagerId, ctx.RequestAborted)) return Results.Unauthorized();
        await store.WriteAuditAsync(request.ManagerId, "central_passkey.authentication_verified", request.AgentId, ctx.RequestAborted);
        return Results.Ok(new { authenticated = true, managerId = request.ManagerId, deviceId = request.DeviceId, agentId = request.AgentId, purpose = "identity_verification_only", remotePowerOn = false });
    }
    catch (Exception ex) when (ex is Fido2VerificationException or ArgumentException or FormatException) { return Results.Unauthorized(); }
}).RequireRateLimiting("central-login");

app.MapGet("/health", (RelayRegistry registry) => Results.Ok(new
{
    status = "online", service = "TIYA Relay Server", protocol = "tiya-relay.v1",
    connectedAgents = registry.AgentCount, activeManagerSessions = registry.ManagerCount,
    remotePowerOn = false, utc = DateTimeOffset.UtcNow
}));

app.Map("/ws/agent", async (HttpContext ctx, RelayRegistry registry, RelayAudit audit) =>
{
    var requestedProtocols = ctx.Request.Headers["Sec-WebSocket-Protocol"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!Bearer(ctx, out var token) || !credentials.TryAgent(token, out var expectedAgent))
    { ctx.Response.StatusCode = 401; return; }
    if (!requestedProtocols.Contains("tiya-relay.v1")) { ctx.Response.StatusCode = 400; return; }
    using var socket = await ctx.WebSockets.AcceptWebSocketAsync("tiya-relay.v1");
    try
    {
        var helloBytes = await ReceiveAsync(socket, 16 * 1024, ctx.RequestAborted);
        using var helloDoc = JsonDocument.Parse(helloBytes);
        var hello = helloDoc.RootElement;
        if (GetString(hello, "type") != "agent.hello" || GetString(hello, "agentId") != expectedAgent ||
            GetString(hello, "protocol") != "tiya-relay.v1" || !TryLong(hello, "seq", out var helloSeq) || helloSeq < 1 ||
            !TryString(hello, "nonce", out var nonce) || nonce.Length is < 16 or > 128)
        { await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "invalid_hello"); return; }

        var session = new AgentSession(expectedAgent, socket);
        if (!registry.TryRegister(session))
        { await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "agent_already_connected"); return; }
        await audit.WriteAsync("agent.connected", expectedAgent, null, "accepted");
        try
        {
            long lastAgentSeq = helloSeq;
            while (socket.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
            {
                using var receiveDeadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                receiveDeadline.CancelAfter(TimeSpan.FromSeconds(25));
                byte[] bytes;
                try { bytes = await ReceiveAsync(socket, 2_100_000, receiveDeadline.Token); }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await session.SendAsync(new { type = "relay.ping", seq = session.NextServerSeq(), sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, ctx.RequestAborted);
                    continue;
                }
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (!TryLong(root, "seq", out var seq) || seq <= lastAgentSeq || !TryString(root, "type", out var type) || !RelayProtocol.AgentMessages.Contains(type))
                    throw new InvalidDataException("Invalid agent envelope or message type.");
                lastAgentSeq = seq;
                if (!TryLong(root, "sentAt", out var sentAt) || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAt) > 300)
                    throw new InvalidDataException("Stale agent message.");
                await session.BroadcastAsync(bytes, ctx.RequestAborted);
                await audit.WriteAsync("agent.message", expectedAgent, type, "forwarded");
            }
        }
        finally
        {
            registry.Remove(session);
            await audit.WriteAsync("agent.disconnected", expectedAgent, null, "closed");
        }
    }
    catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidDataException or OperationCanceledException)
    {
        await audit.WriteAsync("agent.protocol_error", expectedAgent, null, ex.GetType().Name);
        await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "protocol_error");
    }
});

// Stage 46: Wake-on-LAN endpoints are retired and always return 404.
app.Map("/ws/wake/{agentId}", (HttpContext ctx) => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; });
app.Map("/ws/wake-manager/{agentId}", (HttpContext ctx) => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; });

app.Map("/ws/manager/{agentId}", async (HttpContext ctx, string agentId, RelayRegistry registry, RelayAudit audit) =>
{
    var requestedProtocols = ctx.Request.Headers["Sec-WebSocket-Protocol"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    if (!SafeId(agentId) || !requestedProtocols.Contains("tiya-relay.v1")) { ctx.Response.StatusCode = 400; return; }
    var requestOrigin = ctx.Request.Headers.Origin.ToString();
    if (!Uri.TryCreate(requestOrigin, UriKind.Absolute, out var parsedOrigin) ||
        parsedOrigin.Scheme != "https" || !managerOrigins.Contains(parsedOrigin.GetLeftPart(UriPartial.Authority)))
    { ctx.Response.StatusCode = 403; return; }
    var ticketProtocol = requestedProtocols.FirstOrDefault(x => x.StartsWith("tiya-ticket.", StringComparison.Ordinal));
    if (ticketProtocol is null || !TryValidateTicket(ticketProtocol[12..], agentId, ticketSecret, out var ticket) ||
        !await deviceStore.IsActiveAsync(ticket.DeviceId, ticket.ManagerId, ctx.RequestAborted) ||
        !await replayStore.TryConsumeAsync(ticket.Nonce, agentId, ticket.ExpiresAt, ctx.RequestAborted))
    { ctx.Response.StatusCode = 401; return; }
    var managerId = ticket.ManagerId + ":device:" + ticket.DeviceId;
    var agent = registry.Find(agentId);
    if (agent is null) { ctx.Response.StatusCode = 409; return; }
    using var socket = await ctx.WebSockets.AcceptWebSocketAsync("tiya-relay.v1");
    var manager = new ManagerSession(managerId, socket, long.Parse(ticket.DeviceId, System.Globalization.CultureInfo.InvariantCulture));
    if (!agent.TryAddManager(manager)) { await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "session_limit"); return; }
    registry.Track(manager);
    bool managerStillAuthorized;
    try { managerStillAuthorized = await deviceStore.IsActiveAsync(ticket.DeviceId, ticket.ManagerId, ctx.RequestAborted); }
    catch { agent.RemoveManager(manager); registry.Untrack(manager); await manager.CloseAsync("authorization_unavailable", CancellationToken.None); throw; }
    if (!managerStillAuthorized)
    {
        agent.RemoveManager(manager); registry.Untrack(manager);
        await manager.CloseAsync("device_revoked", CancellationToken.None); return;
    }
    await audit.WriteAsync("manager.connected", agentId, null, "manager=" + SafeLogId(managerId));
    try
    {
        long lastManagerSeq = 0;
        while (socket.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
        {
            var bytes = await ReceiveAsync(socket, 64 * 1024, ctx.RequestAborted);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (!TryLong(root, "seq", out var seq) || seq <= lastManagerSeq ||
                !TryString(root, "type", out var type) || !RelayProtocol.ManagerMessages.Contains(type) ||
                !TryLong(root, "sentAt", out var sentAt) || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAt) > 120)
                throw new InvalidDataException("Invalid manager envelope.");
            lastManagerSeq = seq;
            var signed = SignManagerCommand(bytes, root, type, agentId, controlSecrets, powerSecrets);
            var forwarded = ReEnvelope(signed, agent.NextServerSeq());
            await agent.SendAsync(forwarded, ctx.RequestAborted);
            await audit.WriteAsync("manager.command", agentId, type, "manager=" + SafeLogId(managerId));
        }
    }
    catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidDataException or OperationCanceledException)
    {
        await audit.WriteAsync("manager.disconnected", agentId, null, ex.GetType().Name);
        await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation, "session_closed");
    }
    finally
    {
        agent.RemoveManager(manager);
        registry.Untrack(manager);
        // Always terminate any remote-input lease when its manager socket disappears;
        // a remaining viewer must not inherit the previous manager's control session.
        try
        {
            await agent.SendAsync(new { type = "control.session.stop", seq = agent.NextServerSeq(), sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, CancellationToken.None);
            await audit.WriteAsync("control.session.auto_stopped", agentId, "control.session.stop", "manager_disconnected");
        }
        catch { await audit.WriteAsync("control.session.auto_stop_failed", agentId, "control.session.stop", "agent_unavailable"); }
        // If the last manager viewer disappears (including an abrupt browser/network close),
        // explicitly stop capture so the local viewing indicator cannot remain stuck on.
        if (agent.ManagerCount == 0)
        {
            try
            {
                await agent.SendAsync(new { type = "screen.view.stop", seq = agent.NextServerSeq(), sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, CancellationToken.None);
                await audit.WriteAsync("screen.view.auto_stopped", agentId, "screen.view.stop", "last_manager_disconnected");
            }
            catch { await audit.WriteAsync("screen.view.auto_stop_failed", agentId, "screen.view.stop", "agent_unavailable"); }
        }
    }
});

app.Run();


static Dictionary<string, byte[]> LoadAgentSecrets(string variable)
{
    var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    foreach (var item in (Environment.GetEnvironmentVariable(variable) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var parts = item.Split('=', 2);
        if (parts.Length != 2 || !SafeId(parts[0])) throw new InvalidOperationException($"Invalid {variable} entry.");
        byte[] secret;
        try { secret = Convert.FromHexString(parts[1]); } catch { throw new InvalidOperationException($"{variable} values must be 64 hex characters."); }
        if (secret.Length != 32 || !result.TryAdd(parts[0], secret)) throw new InvalidOperationException($"Invalid or duplicate {variable} entry.");
    }
    return result;
}
static byte[] SignManagerCommand(byte[] original, JsonElement root, string type, string agentId,
    Dictionary<string, byte[]> controlSecrets, Dictionary<string, byte[]> powerSecrets)
{
    var node = JsonNode.Parse(original) as JsonObject ?? throw new InvalidDataException("Invalid command JSON.");
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    string GetRequired(string key, int max = 80)
    {
        if (!TryString(root, key, out var value) || value.Length == 0 || value.Length > max) throw new InvalidDataException("Invalid command field: " + key);
        return value;
    }
    long GetLong(string key)
    {
        if (!TryLong(root, key, out var value)) throw new InvalidDataException("Invalid command field: " + key);
        return value;
    }
    int GetInt(string key)
    {
        if (!root.TryGetProperty(key, out var el) || !el.TryGetInt32(out var value)) throw new InvalidDataException("Invalid command field: " + key);
        return value;
    }
    string Sign(byte[] secret, string canonical) => Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(canonical)));
    if (type.StartsWith("control.", StringComparison.Ordinal))
    {
        if (!controlSecrets.TryGetValue(agentId, out var secret)) throw new InvalidDataException("Remote control is not configured for this agent.");
        var session = GetRequired("sessionId");
        if (type == "control.session.start")
        {
            var expiry = GetLong("expiresAt");
            if (expiry <= now || expiry > now + 300) throw new InvalidDataException("Control lease must be within five minutes.");
            node["signature"] = Sign(secret, $"start|{agentId}|{session}|{expiry}");
        }
        else if (type == "control.input")
        {
            var sequence = GetLong("commandSeq"); var at = GetLong("commandAt"); var action = GetRequired("action", 32);
            if (sequence < 1 || (at < now - 30 || at > now + 30) || action is not ("mouse.move" or "mouse.click" or "mouse.wheel" or "key.press" or "key.release_all")) throw new InvalidDataException("Unsupported or stale control command.");
            var x = root.TryGetProperty("x", out var xe) && xe.TryGetDouble(out var xv) ? xv : 0d;
            var y = root.TryGetProperty("y", out var ye) && ye.TryGetDouble(out var yv) ? yv : 0d;
            var value = root.TryGetProperty("value", out var ve) && ve.TryGetInt32(out var vv) ? vv : 0;
            var key = root.TryGetProperty("key", out var ke) && ke.ValueKind == JsonValueKind.String ? ke.GetString() : null;
            if (!double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1 || value is < -1200 or > 1200 || (key?.Length ?? 0) > 16) throw new InvalidDataException("Invalid control coordinates or value.");
            var canonical = FormattableString.Invariant($"cmd|{agentId}|{session}|{sequence}|{at}|{action}|{x:R}|{y:R}|{value}|{key ?? ""}");
            node["signature"] = Sign(secret, canonical);
        }
    }
    else if (type is "power.request" or "power.cancel")
    {
        if (!powerSecrets.TryGetValue(agentId, out var secret)) throw new InvalidDataException("Remote power is not configured for this agent.");
        var requestId = GetRequired("requestId"); var issuedAt = GetLong("issuedAt");
        if ((issuedAt < now - 30 || issuedAt > now + 30)) throw new InvalidDataException("Stale power command.");
        if (type == "power.request")
        {
            var action = GetRequired("action", 16); var delay = GetInt("delaySeconds");
            if (action is not ("shutdown" or "restart") || delay is < 60 or > 900) throw new InvalidDataException("Invalid power request.");
            node["signature"] = Sign(secret, FormattableString.Invariant($"power|{agentId}|{requestId}|{action}|{issuedAt}|{delay}"));
        }
        else node["signature"] = Sign(secret, FormattableString.Invariant($"power-cancel|{agentId}|{requestId}|{issuedAt}"));
    }
    return JsonSerializer.SerializeToUtf8Bytes(node);
}

static bool TryValidateTicket(string raw, string requestedAgent, byte[] secret, out RelayTicketPayload ticket)
{
    ticket = new RelayTicketPayload("", "", "", 0, "");
    try
    {
        var parts = raw.Split('.', 2);
        if (parts.Length != 2 || parts[0].Length > 4096 || parts[1].Length > 128) return false;
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(parts[0]));
        var supplied = FromBase64Url(parts[1]);
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(expected, supplied)) return false;
        var payloadBytes = FromBase64Url(parts[0]);
        using var doc = JsonDocument.Parse(payloadBytes);
        var root = doc.RootElement;
        ticket = new RelayTicketPayload(root.GetProperty("ManagerId").GetString() ?? "", root.GetProperty("DeviceId").GetString() ?? "",
            root.GetProperty("AgentId").GetString() ?? "", root.GetProperty("ExpiresAt").GetInt64(), root.GetProperty("Nonce").GetString() ?? "");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return ticket.ManagerId.Length is >= 1 and <= 64 && long.TryParse(ticket.DeviceId, out var deviceId) && deviceId > 0 &&
            ticket.AgentId == requestedAgent && ticket.ExpiresAt >= now && ticket.ExpiresAt <= now + 65 &&
            ticket.Nonce.Length == 32 && ticket.Nonce.All(Uri.IsHexDigit);
    }
    catch { return false; }
}
static byte[] FromBase64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

static byte[] ReEnvelope(byte[] bytes, long seq)
{
    var node = JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("Invalid JSON envelope.");
    node["seq"] = seq; node["sentAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    return JsonSerializer.SerializeToUtf8Bytes(node);
}
static bool Bearer(HttpContext ctx, out string token)
{
    token = string.Empty;
    var value = ctx.Request.Headers["Authorization"].ToString();
    if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
    token = value[7..].Trim();
    return token.Length is >= 32 and <= 256 && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
static bool SafeId(string value) => value.Length is >= 3 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
static string SafeLogId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12];
static bool TryString(JsonElement e, string key, out string value) { value = ""; return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String && (value = p.GetString() ?? "").Length <= 128; }
static string? GetString(JsonElement e, string key) => e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
static bool TryLong(JsonElement e, string key, out long value) { value = 0; return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.TryGetInt64(out value); }
static async Task<byte[]> ReceiveAsync(WebSocket socket, int maxBytes, CancellationToken ct)
{
    using var ms = new MemoryStream(); var buffer = new byte[8192];
    while (true)
    {
        var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
        if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Peer closed.");
        if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Text frames only.");
        if (ms.Length + result.Count > maxBytes) throw new InvalidDataException("Frame too large.");
        ms.Write(buffer, 0, result.Count);
        if (result.EndOfMessage) return ms.ToArray();
    }
}
static async Task CloseQuietly(WebSocket socket, WebSocketCloseStatus status, string reason)
{
    try { if (socket.State == WebSocketState.Open) await socket.CloseAsync(status, reason, CancellationToken.None); } catch { }
}

record DeviceSyncRequest(string ManagerId, long DeviceId, bool Active, long Revision, long IssuedAt, string Nonce);

sealed class DeviceAuthorizationStore(IWebHostEnvironment env)
{
    private string _dbPath = "";
    public async Task InitializeAsync()
    {
        var dir = Path.Combine(env.ContentRootPath, "data"); Directory.CreateDirectory(dir);
        _dbPath = Path.Combine(dir, "relay-security.db");
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared"); await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS manager_device_authorizations(device_id INTEGER PRIMARY KEY, manager_id TEXT NOT NULL, is_active INTEGER NOT NULL, revision INTEGER NOT NULL, last_nonce_hash TEXT NOT NULL, updated_at INTEGER NOT NULL); CREATE INDEX IF NOT EXISTS ix_manager_device_auth_active ON manager_device_authorizations(is_active);";
        await cmd.ExecuteNonQueryAsync();
    }
    public async Task<bool> ApplyAsync(long deviceId, string managerId, bool active, long revision, string nonce, CancellationToken ct)
    {
        var nonceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared"); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO manager_device_authorizations(device_id,manager_id,is_active,revision,last_nonce_hash,updated_at) VALUES($id,$manager,$active,$revision,$nonce,$now) ON CONFLICT(device_id) DO UPDATE SET manager_id=excluded.manager_id,is_active=excluded.is_active,revision=excluded.revision,last_nonce_hash=excluded.last_nonce_hash,updated_at=excluded.updated_at WHERE excluded.revision>manager_device_authorizations.revision";
        cmd.Parameters.AddWithValue("$id",deviceId); cmd.Parameters.AddWithValue("$manager",managerId); cmd.Parameters.AddWithValue("$active",active?1:0); cmd.Parameters.AddWithValue("$revision",revision); cmd.Parameters.AddWithValue("$nonce",nonceHash); cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }
    public async Task<bool> IsActiveAsync(string deviceId, string managerId, CancellationToken ct)
    {
        if (!long.TryParse(deviceId,out var id) || id<=0) return false;
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared"); await db.OpenAsync(ct);
        await using var cmd=db.CreateCommand(); cmd.CommandText="SELECT COUNT(*) FROM manager_device_authorizations WHERE device_id=$id AND manager_id=$manager AND is_active=1"; cmd.Parameters.AddWithValue("$id",id); cmd.Parameters.AddWithValue("$manager",managerId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))==1;
    }
}

sealed class TicketReplayStore(IWebHostEnvironment env)
{
    private string _dbPath = "";
    private readonly SemaphoreSlim _init = new(1, 1);
    public async Task InitializeAsync()
    {
        await _init.WaitAsync();
        try
        {
            if (_dbPath.Length > 0) return;
            var dir = Path.Combine(env.ContentRootPath, "data");
            Directory.CreateDirectory(dir);
            _dbPath = Path.Combine(dir, "relay-security.db");
            await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS consumed_ticket_nonces(nonce_hash TEXT PRIMARY KEY, agent_id TEXT NOT NULL, expires_at INTEGER NOT NULL, consumed_at INTEGER NOT NULL); CREATE INDEX IF NOT EXISTS ix_consumed_ticket_expiry ON consumed_ticket_nonces(expires_at);";
            await cmd.ExecuteNonQueryAsync();
        }
        finally { _init.Release(); }
    }
    public async Task<bool> TryConsumeAsync(string nonce, string agentId, long expiresAt, CancellationToken ct)
    {
        if (_dbPath.Length == 0) throw new InvalidOperationException("Ticket replay store is not initialized.");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared");
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using (var cleanup = db.CreateCommand())
        {
            cleanup.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)tx;
            cleanup.CommandText = "DELETE FROM consumed_ticket_nonces WHERE expires_at < $now";
            cleanup.Parameters.AddWithValue("$now", now);
            await cleanup.ExecuteNonQueryAsync(ct);
        }
        await using var insert = db.CreateCommand();
        insert.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)tx;
        insert.CommandText = "INSERT OR IGNORE INTO consumed_ticket_nonces(nonce_hash,agent_id,expires_at,consumed_at) VALUES($hash,$agent,$expiry,$now)";
        insert.Parameters.AddWithValue("$hash", hash);
        insert.Parameters.AddWithValue("$agent", agentId);
        insert.Parameters.AddWithValue("$expiry", expiresAt);
        insert.Parameters.AddWithValue("$now", now);
        var inserted = await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return inserted == 1;
    }
}

record CentralPasskeySyncRequest(string ManagerId, string Username, string CredentialId, string PublicKey, string UserHandle, uint SignCount, bool Active, long IssuedAt, string Nonce);
record CentralPasskeyOptionsRequest(string Username, long DeviceId, string AgentId);
record CentralPasskeyCompleteRequest(string ChallengeId, string ManagerId, long DeviceId, string AgentId, AuthenticatorAssertionRawResponse Response);
record CentralCredentialRow(byte[] CredentialId, byte[] PublicKey, byte[] UserHandle, uint SignCount);

sealed class CentralPasskeyStore(IWebHostEnvironment env)
{
    private string _dbPath = "";
    public async Task InitializeAsync()
    {
        var dir = Path.Combine(env.ContentRootPath, "data"); Directory.CreateDirectory(dir); _dbPath = Path.Combine(dir, "relay-security.db");
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared"); await db.OpenAsync();
        await using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE IF NOT EXISTS central_passkey_credentials(manager_id TEXT NOT NULL,username TEXT NOT NULL COLLATE NOCASE,credential_id BLOB NOT NULL PRIMARY KEY,public_key BLOB NOT NULL,user_handle BLOB NOT NULL,sign_count INTEGER NOT NULL,active INTEGER NOT NULL,updated_at TEXT NOT NULL); CREATE INDEX IF NOT EXISTS ix_central_passkey_user ON central_passkey_credentials(username,active); CREATE TABLE IF NOT EXISTS central_passkey_challenges(id TEXT PRIMARY KEY,manager_id TEXT NOT NULL,device_id INTEGER NOT NULL,agent_id TEXT NOT NULL,challenge_hash BLOB NOT NULL,options_json TEXT NOT NULL,expires_at TEXT NOT NULL,consumed_at TEXT NULL); CREATE TABLE IF NOT EXISTS central_passkey_sync_nonces(nonce_hash TEXT PRIMARY KEY,expires_at TEXT NOT NULL); CREATE INDEX IF NOT EXISTS ix_central_passkey_challenge_expiry ON central_passkey_challenges(expires_at,consumed_at); CREATE TABLE IF NOT EXISTS central_identity_audit(id INTEGER PRIMARY KEY AUTOINCREMENT,manager_id TEXT NOT NULL,action TEXT NOT NULL,entity_id TEXT NOT NULL,created_at TEXT NOT NULL);"; await cmd.ExecuteNonQueryAsync();
    }
    public async Task<bool> TryUseSyncNonceAsync(string nonce,CancellationToken ct) { await using var db=await Open(ct); await using var cmd=db.CreateCommand(); cmd.CommandText="DELETE FROM central_passkey_sync_nonces WHERE expires_at<$n; INSERT OR IGNORE INTO central_passkey_sync_nonces(nonce_hash,expires_at) VALUES($h,$e); SELECT changes();"; cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));cmd.Parameters.AddWithValue("$h",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))));cmd.Parameters.AddWithValue("$e",DateTimeOffset.UtcNow.AddMinutes(3).ToString("O"));return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))==1; }
    public async Task<bool> UpsertAsync(string manager,string username,byte[] id,byte[] key,byte[] handle,uint counter,bool active,CancellationToken ct)
    { await using var db=await Open(ct); await using var cmd=db.CreateCommand(); cmd.CommandText="INSERT INTO central_passkey_credentials(manager_id,username,credential_id,public_key,user_handle,sign_count,active,updated_at) VALUES($m,$u,$id,$pk,$uh,$sc,$a,$n) ON CONFLICT(credential_id) DO UPDATE SET username=excluded.username,public_key=excluded.public_key,user_handle=excluded.user_handle,sign_count=MAX(central_passkey_credentials.sign_count,excluded.sign_count),active=excluded.active,updated_at=excluded.updated_at WHERE central_passkey_credentials.manager_id=excluded.manager_id"; cmd.Parameters.AddWithValue("$m",manager);cmd.Parameters.AddWithValue("$u",username);cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$pk",key);cmd.Parameters.AddWithValue("$uh",handle);cmd.Parameters.AddWithValue("$sc",(long)counter);cmd.Parameters.AddWithValue("$a",active?1:0);cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O")); return await cmd.ExecuteNonQueryAsync(ct)==1; }
    public async Task<string?> ResolveManagerAsync(string username,CancellationToken ct) { await using var db=await Open(ct); await using var cmd=db.CreateCommand();cmd.CommandText="SELECT manager_id FROM central_passkey_credentials WHERE username=$u COLLATE NOCASE AND active=1 LIMIT 1";cmd.Parameters.AddWithValue("$u",username);return await cmd.ExecuteScalarAsync(ct) as string; }
    public async Task<List<byte[]>> GetCredentialIdsAsync(string manager,CancellationToken ct) { var list=new List<byte[]>();await using var db=await Open(ct);await using var cmd=db.CreateCommand();cmd.CommandText="SELECT credential_id FROM central_passkey_credentials WHERE manager_id=$m AND active=1";cmd.Parameters.AddWithValue("$m",manager);await using var r=await cmd.ExecuteReaderAsync(ct);while(await r.ReadAsync(ct))list.Add((byte[])r[0]);return list; }
    public async Task<string> CreateChallengeAsync(string manager,long deviceId,string agentId,string json,CancellationToken ct) { var id=Guid.NewGuid().ToString("N");var challenge=GetChallenge(json);await using var db=await Open(ct);await using var clean=db.CreateCommand();clean.CommandText="DELETE FROM central_passkey_challenges WHERE expires_at<$n OR consumed_at IS NOT NULL";clean.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));await clean.ExecuteNonQueryAsync(ct);await using var cmd=db.CreateCommand();cmd.CommandText="INSERT INTO central_passkey_challenges(id,manager_id,device_id,agent_id,challenge_hash,options_json,expires_at) VALUES($id,$m,$d,$a,$h,$o,$e)";cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$m",manager);cmd.Parameters.AddWithValue("$d",deviceId);cmd.Parameters.AddWithValue("$a",agentId);cmd.Parameters.AddWithValue("$h",SHA256.HashData(challenge));cmd.Parameters.AddWithValue("$o",json);cmd.Parameters.AddWithValue("$e",DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"));await cmd.ExecuteNonQueryAsync(ct);return id; }
    public async Task<string?> ConsumeChallengeAsync(string id,string manager,long deviceId,string agentId,CancellationToken ct) { await using var db=await Open(ct);await using var tx=await db.BeginTransactionAsync(ct);string? json=null;byte[]? hash=null;await using(var q=db.CreateCommand()){q.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)tx;q.CommandText="SELECT options_json,challenge_hash FROM central_passkey_challenges WHERE id=$id AND manager_id=$m AND device_id=$d AND agent_id=$a AND consumed_at IS NULL AND expires_at>$n";q.Parameters.AddWithValue("$id",id);q.Parameters.AddWithValue("$m",manager);q.Parameters.AddWithValue("$d",deviceId);q.Parameters.AddWithValue("$a",agentId);q.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));await using var r=await q.ExecuteReaderAsync(ct);if(await r.ReadAsync(ct)){json=r.GetString(0);hash=(byte[])r[1];}}if(json is null||hash is null){await tx.RollbackAsync(ct);return null;}if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(GetChallenge(json)),hash)){await tx.RollbackAsync(ct);return null;}await using(var u=db.CreateCommand()){u.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)tx;u.CommandText="UPDATE central_passkey_challenges SET consumed_at=$n WHERE id=$id AND consumed_at IS NULL";u.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));u.Parameters.AddWithValue("$id",id);if(await u.ExecuteNonQueryAsync(ct)!=1){await tx.RollbackAsync(ct);return null;}}await tx.CommitAsync(ct);return json; }
    public async Task<CentralCredentialRow?> FindCredentialAsync(string manager,byte[] id,CancellationToken ct) { await using var db=await Open(ct);await using var cmd=db.CreateCommand();cmd.CommandText="SELECT credential_id,public_key,user_handle,sign_count FROM central_passkey_credentials WHERE manager_id=$m AND credential_id=$id AND active=1";cmd.Parameters.AddWithValue("$m",manager);cmd.Parameters.AddWithValue("$id",id);await using var r=await cmd.ExecuteReaderAsync(ct);if(!await r.ReadAsync(ct))return null;return new((byte[])r[0],(byte[])r[1],(byte[])r[2],checked((uint)Math.Clamp(r.GetInt64(3),0,uint.MaxValue))); }
    public async Task UpdateCounterAsync(byte[] id,uint counter,CancellationToken ct) { await using var db=await Open(ct);await using var cmd=db.CreateCommand();cmd.CommandText="UPDATE central_passkey_credentials SET sign_count=CASE WHEN $c=0 THEN sign_count ELSE MAX(sign_count,$c) END,updated_at=$n WHERE credential_id=$id AND active=1";cmd.Parameters.AddWithValue("$c",(long)counter);cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));cmd.Parameters.AddWithValue("$id",id);await cmd.ExecuteNonQueryAsync(ct); }
    public async Task WriteAuditAsync(string manager,string action,string entity,CancellationToken ct) { await using var db=await Open(ct);await using var cmd=db.CreateCommand();cmd.CommandText="INSERT INTO central_identity_audit(manager_id,action,entity_id,created_at) VALUES($m,$a,$e,$n)";cmd.Parameters.AddWithValue("$m",manager);cmd.Parameters.AddWithValue("$a",action);cmd.Parameters.AddWithValue("$e",entity);cmd.Parameters.AddWithValue("$n",DateTimeOffset.UtcNow.ToString("O"));await cmd.ExecuteNonQueryAsync(ct); }
    private async Task<Microsoft.Data.Sqlite.SqliteConnection> Open(CancellationToken ct) { var db=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared");await db.OpenAsync(ct);return db; }
    private static byte[] GetChallenge(string json) { using var d=JsonDocument.Parse(json);var s=d.RootElement.GetProperty("challenge").GetString()??throw new FormatException();s=s.Replace('-','+').Replace('_','/');s+=new string('=',(4-s.Length%4)%4);return Convert.FromBase64String(s); }
}

sealed class RelayCredentials
{
    private readonly Dictionary<string, string> _agents;
    private RelayCredentials(Dictionary<string, string> agents) { _agents = agents; }
    public static RelayCredentials Load()
    {
        var agents = Parse(Environment.GetEnvironmentVariable("TIYA_RELAY_AGENT_CREDENTIALS"));
        if (agents.Count == 0) throw new InvalidOperationException("Configure TIYA_RELAY_AGENT_CREDENTIALS before startup.");
        return new(agents);
    }
    public bool TryAgent(string token, out string id) => Try(_agents, token, out id);
    private static bool Try(Dictionary<string, string> map, string token, out string id)
    {
        id = ""; foreach (var item in map) { var a = SHA256.HashData(Encoding.UTF8.GetBytes(item.Value)); var b = SHA256.HashData(Encoding.UTF8.GetBytes(token)); if (CryptographicOperations.FixedTimeEquals(a, b)) { id = item.Key; return true; } } return false;
    }
    private static bool IsSafeAgentId(string value) => value.Length is >= 3 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static Dictionary<string, string> Parse(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split('=', 2); if (parts.Length != 2 || !IsSafeAgentId(parts[0]) || parts[1].Length < 32 || parts[1].Length > 256 || !parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) throw new InvalidOperationException("Invalid relay credential entry.");
            if (!result.TryAdd(parts[0], parts[1])) throw new InvalidOperationException("Duplicate relay identity.");
        }
        return result;
    }
}

sealed class RelayRegistry
{
    private readonly ConcurrentDictionary<string, AgentSession> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, ManagerSession>> _deviceSessions = new();
    public int AgentCount => _agents.Count;
    public int ManagerCount => _agents.Values.Sum(x => x.ManagerCount);
    public AgentSession? Find(string id) => _agents.TryGetValue(id, out var s) ? s : null;
    public bool TryRegister(AgentSession session) => _agents.TryAdd(session.AgentId, session);
    public void Track(ManagerSession session)
    {
        if (session.DeviceId is not long id) return;
        _deviceSessions.GetOrAdd(id, _ => new ConcurrentDictionary<string, ManagerSession>(StringComparer.Ordinal))[session.SessionKey] = session;
    }
    public void Untrack(ManagerSession session)
    {
        if (session.DeviceId is not long id || !_deviceSessions.TryGetValue(id, out var sessions)) return;
        sessions.TryRemove(session.SessionKey, out _);
        if (sessions.IsEmpty) ((ICollection<KeyValuePair<long, ConcurrentDictionary<string, ManagerSession>>>)_deviceSessions).Remove(new(id, sessions));
    }
    public async Task<int> RevokeDeviceAsync(long deviceId, string reason)
    {
        if (!_deviceSessions.TryGetValue(deviceId, out var sessions)) return 0;
        var active = sessions.Values.ToArray();
        foreach (var session in active) await session.CloseAsync(reason, CancellationToken.None);
        return active.Length;
    }
    public void Remove(AgentSession session)
    {
        if (_agents.TryGetValue(session.AgentId, out var current) && ReferenceEquals(current, session))
            ((ICollection<KeyValuePair<string, AgentSession>>)_agents).Remove(new(session.AgentId, session));
    }
}
sealed class AgentSession(string agentId, WebSocket socket)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ManagerSession> _managers = new(StringComparer.Ordinal);
    private readonly object _managerGate = new();
    private long _serverSeq;
    public string AgentId { get; } = agentId;
    public int ManagerCount => _managers.Count;
    public long NextServerSeq() => Interlocked.Increment(ref _serverSeq);
    public bool TryAddManager(ManagerSession manager) { lock (_managerGate) return _managers.Count < 2 && _managers.TryAdd(manager.ManagerId, manager); }
    public void RemoveManager(ManagerSession manager) => ((ICollection<KeyValuePair<string, ManagerSession>>)_managers).Remove(new(manager.ManagerId, manager));
    public async Task SendAsync(byte[] bytes, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct); try { if (socket.State != WebSocketState.Open) throw new WebSocketException("Agent offline."); await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct); } finally { _sendLock.Release(); }
    }
    public async Task SendAsync(object value, CancellationToken ct) => await SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), ct);
    public async Task BroadcastAsync(byte[] bytes, CancellationToken ct)
    {
        foreach (var manager in _managers.Values)
        { try { await manager.SendAsync(bytes, ct); } catch { RemoveManager(manager); } }
    }
}
sealed class ManagerSession(string managerId, WebSocket socket, long? deviceId = null)
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    public string ManagerId { get; } = managerId;
    public long? DeviceId { get; } = deviceId;
    public string SessionKey { get; } = Guid.NewGuid().ToString("N");
    public async Task SendAsync(byte[] bytes, CancellationToken ct)
    { await _sendLock.WaitAsync(ct); try { if (socket.State == WebSocketState.Open) await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct); } finally { _sendLock.Release(); } }
    public async Task CloseAsync(string reason, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try { if (socket.State == WebSocketState.Open) await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, ct); }
        catch { }
        finally { _sendLock.Release(); }
    }
}
sealed class RelayAudit(IWebHostEnvironment env)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public async Task WriteAsync(string evt, string agent, string? messageType, string result)
    {
        var dir = Path.Combine(env.ContentRootPath, "data"); Directory.CreateDirectory(dir);
        var row = JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, evt, agentId = agent, messageType, result });
        await Gate.WaitAsync(); try { await File.AppendAllTextAsync(Path.Combine(dir, "relay-audit.jsonl"), row + Environment.NewLine, Encoding.UTF8); } finally { Gate.Release(); }
    }
}
static class RelayProtocol
{
    public static readonly HashSet<string> ManagerMessages = new(StringComparer.Ordinal)
    { "agent.health.request", "screen.view.start", "screen.view.stop", "screen.capture.request", "control.session.start", "control.input", "control.session.stop", "power.request", "power.cancel" };
    public static readonly HashSet<string> AgentMessages = new(StringComparer.Ordinal)
    { "agent.pong", "agent.health.response", "agent.screen.view.started", "agent.screen.view.stopped", "agent.screen.frame", "agent.control.denied", "agent.control.started", "agent.control.ack", "agent.control.stopped", "agent.power.denied", "agent.power.scheduled", "agent.power.cancelled", "agent.power.cancel.denied", "agent.error" };
}

sealed record RelayTicketPayload(string ManagerId, string DeviceId, string AgentId, long ExpiresAt, string Nonce);
