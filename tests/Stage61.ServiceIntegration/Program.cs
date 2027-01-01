using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

var root = FindRoot();
var temp = Path.Combine(Path.GetTempPath(), "tiya-svc-it-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
var failed = new List<string>();
var passed = 0;
Process? manager = null, relay = null;
try
{
    var db = Path.Combine(temp, "manager.db");
    await SeedDb(db);
    var apiPort = FreePort();
    var api = "http://127.0.0.1:" + apiPort;
    manager = Start(root, "src/TiyaPos.ManagerApi/TiyaPos.ManagerApi.csproj", temp,
        ("TIYA_API_URL", api), ("TIYA_DB_PATH", db), ("ASPNETCORE_ENVIRONMENT", "Production"), ("DOTNET_ENVIRONMENT", "Production"));
    using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false };
    using var client = new HttpClient(handler) { BaseAddress = new Uri(api) };
    await Ready(client, "/api/health");
    await Check("Manager API health", async () => { using var r = await client.GetAsync("/api/health"); Assert(r.StatusCode == HttpStatusCode.OK, "health status " + (int)r.StatusCode); });
    await Check("Manager v1 feature flags fail closed", async () =>
    {
        using var r = await client.GetAsync("/api/app/features"); r.EnsureSuccessStatusCode();
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(!j.RootElement.GetProperty("remoteAccessEnabled").GetBoolean(), "remote access enabled");
        Assert(!j.RootElement.GetProperty("passkeysEnabled").GetBoolean(), "passkeys enabled");
    });
    await Check("Unauthenticated manager session returns 401", async () =>
    { using var r = await client.GetAsync("/api/auth/me"); Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode); });
    using var anonymousClient = new HttpClient { BaseAddress = new Uri(api) };
    await Check("Manager report endpoint denies anonymous callers", async () =>
    { using var r = await anonymousClient.GetAsync("/api/manager/summary"); Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode); });
    string csrf = "";
    await Check("Antiforgery token endpoint", async () =>
    {
        using var r = await client.GetAsync("/api/security/csrf"); r.EnsureSuccessStatusCode();
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        csrf = j.RootElement.GetProperty("requestToken").GetString() ?? "";
        Assert(csrf.Length > 20, "missing token");
    });
    await Check("Locked manager account is rejected with 423", async () =>
    {
        using var q = Post(api, "/api/auth/login", csrf, new { username = "locked", password = "Tiya-Test-Only!" });
        using var r = await client.SendAsync(q);
        Assert((int)r.StatusCode == 423, "locked login status " + (int)r.StatusCode);
    });
    await Check("Unsafe login without antiforgery token rejected", async () =>
    {
        using var q = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { username = "manager", password = "Tiya-Test-Only!" }) };
        q.Headers.TryAddWithoutValidation("Origin", api);
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400, got " + (int)r.StatusCode);
    });
    await Check("Manager login establishes cookie session", async () =>
    {
        using var q = Post(api, "/api/auth/login", csrf, new { username = "manager", password = "Tiya-Test-Only!" });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.OK, "login " + (int)r.StatusCode + ": " + await r.Content.ReadAsStringAsync());
    });
    await Check("Store settings endpoint denies anonymous callers", async () =>
    { using var r = await anonymousClient.GetAsync("/api/manager/store-settings"); Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode); });
    await Check("Authenticated session resolves manager principal", async () =>
    {
        using var r = await client.GetAsync("/api/auth/me"); Assert(r.StatusCode == HttpStatusCode.OK, "status " + (int)r.StatusCode);
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("username").GetString() == "manager", "wrong principal");
    });
    await Check("Store settings rejects a POST without an antiforgery header", async () =>
    {
        using var q = new HttpRequestMessage(HttpMethod.Post, "/api/manager/store-settings")
        {
            Content = JsonContent.Create(new { expectedRevision = 0, storeName = "TIYA", receiptTitle = "Receipt", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true })
        };
        q.Headers.TryAddWithoutValidation("Origin", api);
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400 without CSRF header, got " + (int)r.StatusCode);
    });
    await Check("Store settings rejects an invalid antiforgery token", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", "invalid-antiforgery-token", new { expectedRevision = 0, storeName = "TIYA", receiptTitle = "Receipt", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400 for invalid CSRF token, got " + (int)r.StatusCode);
    });
    await Check("Store settings rejects a cross-origin write", async () =>
    {
        using var q = Post("https://attacker.invalid", "/api/manager/store-settings", csrf, new { expectedRevision = 0, storeName = "TIYA", receiptTitle = "Receipt", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.Forbidden, "expected 403 for cross-origin write, got " + (int)r.StatusCode);
    });
    await Check("Store settings starts at revision zero when no row exists", async () =>
    {
        using var r = await client.GetAsync("/api/manager/store-settings");
        Assert(r.StatusCode == HttpStatusCode.OK, "status " + (int)r.StatusCode);
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(!j.RootElement.GetProperty("exists").GetBoolean(), "unexpected settings row");
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 0, "initial revision was not zero");
    });
    csrf = await RefreshCsrf(client);
    await Check("Store settings rejects invalid payment configuration", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 0, storeName = "بوتیک وحید", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = false, cardEnabled = false, debtEnabled = false });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400, got " + (int)r.StatusCode);
    });
    csrf = await RefreshCsrf(client);
    await Check("Manager can create store settings with revision one", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 0, storeName = "بوتیک وحید", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        var responseBody = await r.Content.ReadAsStringAsync();
        Assert(r.StatusCode == HttpStatusCode.OK, "save status " + (int)r.StatusCode + ": " + responseBody);
        using var j = JsonDocument.Parse(responseBody);
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 1, "first revision was not one");
        Assert(j.RootElement.GetProperty("settings").GetProperty("currencyDisplay").GetString() == "تومان", "currency was not normalized");
    });
    await Check("Store settings read returns persisted values and revision", async () =>
    {
        using var r = await client.GetAsync("/api/manager/store-settings");
        Assert(r.StatusCode == HttpStatusCode.OK, "status " + (int)r.StatusCode);
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("exists").GetBoolean(), "settings row missing");
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 1, "persisted revision mismatch");
        var settings = j.RootElement.GetProperty("settings");
        Assert(settings.GetProperty("storeName").GetString() == "بوتیک وحید", "store name mismatch");
        Assert(settings.GetProperty("receiptTitle").GetString() == "رسید فروش", "receipt title mismatch");
        Assert(settings.GetProperty("lowStockThreshold").GetInt32() == 3, "threshold mismatch");
    });
    csrf = await RefreshCsrf(client);
    await Check("Store settings rejects stale optimistic-concurrency revision", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 0, storeName = "نسخه قدیمی", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        var responseBody = await r.Content.ReadAsStringAsync();
        Assert(r.StatusCode == HttpStatusCode.Conflict, "expected 409, got " + (int)r.StatusCode + ": " + responseBody);
        using var j = JsonDocument.Parse(responseBody);
        Assert(j.RootElement.GetProperty("code").GetString() == "revision_conflict", "conflict code mismatch");
        Assert(j.RootElement.GetProperty("currentRevision").GetInt64() == 1, "current revision mismatch");
    });
    csrf = await RefreshCsrf(client);
    await Check("Store settings validation failure does not mutate persisted revision", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 1, storeName = "بوتیک وحید", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = -1, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400, got " + (int)r.StatusCode);
        using var read = await client.GetAsync("/api/manager/store-settings");
        using var j = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 1, "invalid update changed revision");
    });
    await Check("Concurrent store settings writes serialize on the same revision", async () =>
    {
        var first = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 1, storeName = "بوتیک وحید الف", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 4, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        var second = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 1, storeName = "بوتیک وحید ب", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 5, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        var responses = await Task.WhenAll(client.SendAsync(first), client.SendAsync(second));
        using var firstResponse = responses[0];
        using var secondResponse = responses[1];
        var statuses = new[] { firstResponse.StatusCode, secondResponse.StatusCode };
        Assert(statuses.Count(x => x == HttpStatusCode.OK) == 1, "exactly one concurrent write must succeed: " + string.Join(",", statuses.Select(x => (int)x)));
        Assert(statuses.Count(x => x == HttpStatusCode.Conflict) == 1, "the losing concurrent write must return 409: " + string.Join(",", statuses.Select(x => (int)x)));
        using var read = await client.GetAsync("/api/manager/store-settings");
        using var j = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 2, "concurrent writes advanced revision more than once");
    });
    await Check("Store settings trims text and accepts the inclusive maximum stock threshold", async () =>
    {
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 2, storeName = "  بوتیک وحید  ", receiptTitle = "  رسید فروش  ", currencyDisplay = "تومان", lowStockThreshold = 100000, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        var responseBody = await r.Content.ReadAsStringAsync();
        Assert(r.StatusCode == HttpStatusCode.OK, "expected 200 at inclusive maximum, got " + (int)r.StatusCode + ": " + responseBody);
        using var j = JsonDocument.Parse(responseBody);
        var settings = j.RootElement.GetProperty("settings");
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 3, "normalized update revision mismatch");
        Assert(settings.GetProperty("storeName").GetString() == "بوتیک وحید", "store name was not trimmed");
        Assert(settings.GetProperty("receiptTitle").GetString() == "رسید فروش", "receipt title was not trimmed");
        Assert(settings.GetProperty("lowStockThreshold").GetInt32() == 100000, "maximum threshold was not preserved");
    });
    await Check("Store settings rejects overlong names and receipt titles without mutation", async () =>
    {
        csrf = await RefreshCsrf(client);
        using (var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 3, storeName = new string('م', 81), receiptTitle = new string('ر', 120), currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true }))
        using (var r = await client.SendAsync(q))
            Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400 for 81-character store name, got " + (int)r.StatusCode);
        csrf = await RefreshCsrf(client);
        using (var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 3, storeName = new string('م', 80), receiptTitle = new string('ر', 121), currencyDisplay = "تومان", lowStockThreshold = 3, cashEnabled = true, cardEnabled = true, debtEnabled = true }))
        using (var r = await client.SendAsync(q))
            Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400 for 121-character receipt title, got " + (int)r.StatusCode);
        using var read = await client.GetAsync("/api/manager/store-settings");
        using var j = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 3, "overlong text update mutated revision");
    });
    await Check("Store settings rejects values above the stock threshold maximum without mutation", async () =>
    {
        csrf = await RefreshCsrf(client);
        using var q = Post(api, "/api/manager/store-settings", csrf, new { expectedRevision = 3, storeName = "بوتیک وحید", receiptTitle = "رسید فروش", currencyDisplay = "تومان", lowStockThreshold = 100001, cashEnabled = true, cardEnabled = true, debtEnabled = true });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.BadRequest, "expected 400 above maximum, got " + (int)r.StatusCode);
        using var read = await client.GetAsync("/api/manager/store-settings");
        using var j = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("revision").GetInt64() == 3, "out-of-range update mutated revision");
    });
    await Check("Store settings save writes an audit record atomically", async () =>
    {
        await using var auditDb = new SqliteConnection("Data Source=" + db); await auditDb.OpenAsync();
        await using var audit = auditDb.CreateCommand();
        audit.CommandText = "SELECT COUNT(*) FROM audit_log WHERE actor='manager' AND action='store_settings.synced_from_manager' AND entity_type='store_settings' AND entity_id='store'";
        Assert(Convert.ToInt64(await audit.ExecuteScalarAsync()) == 3, "expected exactly one audit event per successful settings save");
    });
    await Check("Passkey status endpoint remains disabled", async () =>
    {
        using var r = await client.GetAsync("/api/security/passkeys/status"); Assert(r.StatusCode == HttpStatusCode.OK, "status " + (int)r.StatusCode);
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(!j.RootElement.GetProperty("enabled").GetBoolean(), "passkeys enabled");
    });
    csrf = await RefreshCsrf(client);
    await Check("Remote ticket issuance fails closed in v1", async () =>
    {
        using var q = Post(api, "/api/manager/relay/ticket", csrf, new { agentId = "agent-demo" });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.ServiceUnavailable, "expected 503, got " + (int)r.StatusCode);
    });
    csrf = await RefreshCsrf(client);
    await Check("Logout invalidates manager cookie", async () =>
    {
        using var q = Post(api, "/api/auth/logout", csrf, new { });
        using var r = await client.SendAsync(q); Assert(r.StatusCode == HttpStatusCode.OK, "logout " + (int)r.StatusCode);
        using var after = await client.GetAsync("/api/auth/me");
        Assert(after.StatusCode == HttpStatusCode.Unauthorized, "session remained active");
    });
    csrf = await RefreshCsrf(client);
    await Check("Non-manager account cannot establish manager session", async () =>
    {
        using var q = Post(api, "/api/auth/login", csrf, new { username = "seller", password = "Tiya-Test-Only!" });
        using var r = await client.SendAsync(q);
        Assert(r.StatusCode == HttpStatusCode.Unauthorized, "seller login status " + (int)r.StatusCode);
    });
    var relayPort = FreePort();
    var relayUrl = "http://127.0.0.1:" + relayPort;
    var relayRoot = Path.Combine(temp, "relay-content"); Directory.CreateDirectory(relayRoot);
    const string agent = "agent-demo";
    const string agentToken = "integration-agent-token-0123456789-abcdef";
    var ticketKey = Enumerable.Repeat((byte)0x41, 32).ToArray();
    var syncKey = Enumerable.Repeat((byte)0x42, 32).ToArray();
    relay = Start(root, "src/TiyaPos.RelayServer/TiyaPos.RelayServer.csproj", relayRoot,
        ("ASPNETCORE_URLS", relayUrl), ("ASPNETCORE_ENVIRONMENT", "Production"), ("DOTNET_ENVIRONMENT", "Production"),
        ("TIYA_RELAY_AGENT_CREDENTIALS", agent + "=" + agentToken), ("TIYA_RELAY_TICKET_SECRET", Convert.ToHexString(ticketKey)),
        ("TIYA_RELAY_DEVICE_SYNC_SECRET", Convert.ToHexString(syncKey)), ("TIYA_MANAGER_RELAY_AGENT_IDS", agent), ("ASPNETCORE_CONTENTROOT", relayRoot),
        ("TIYA_CENTRAL_IDENTITY_ENABLED", "0"));
    using var relayClient = new HttpClient { BaseAddress = new Uri(relayUrl) };
    await Ready(relayClient, "/health");
    await Check("Relay health and protocol", async () =>
    {
        using var r = await relayClient.GetAsync("/health"); r.EnsureSuccessStatusCode();
        using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("protocol").GetString() == "tiya-relay.v1", "protocol mismatch");
    });
    await Check("Retired Wake-on-LAN endpoint returns 404", async () =>
    { using var r = await relayClient.GetAsync("/ws/wake/" + agent); Assert(r.StatusCode == HttpStatusCode.NotFound, "status " + (int)r.StatusCode); });
    await Check("Device sync rejects unsigned request", async () =>
    {
        using var r = await relayClient.PostAsJsonAsync("/internal/devices/sync",
            new { managerId = "77", deviceId = 9, active = true, revision = 1, issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), nonce = Hex(16) });
        Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode);
    });
    await Check("Device sync rejects an invalid HMAC signature", async () =>
    {
        using var r = await Sync(relayClient, syncKey, "77", 9, true, 1, Hex(16), corruptSignature: true);
        Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode);
    });
    await Check("Device sync rejects an expired signed request", async () =>
    {
        using var r = await Sync(relayClient, syncKey, "77", 9, true, 1, Hex(16), issuedAt: DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds());
        Assert(r.StatusCode == HttpStatusCode.Unauthorized, "status " + (int)r.StatusCode);
    });
    await Check("Device sync accepts valid HMAC", async () =>
    {
        using var r = await Sync(relayClient, syncKey, "77", 9, true, 1, Hex(16));
        Assert(r.StatusCode == HttpStatusCode.OK, "status " + (int)r.StatusCode + ": " + await r.Content.ReadAsStringAsync());
    });
    await Check("Device sync rejects stale revision", async () =>
    {
        using var r = await Sync(relayClient, syncKey, "77", 9, false, 1, Hex(16));
        Assert(r.StatusCode == HttpStatusCode.Conflict, "status " + (int)r.StatusCode);
    });

    using var agentSocket = new ClientWebSocket();
    agentSocket.Options.AddSubProtocol("tiya-relay.v1");
    agentSocket.Options.SetRequestHeader("Authorization", "Bearer " + agentToken);
    await agentSocket.ConnectAsync(Ws(relayUrl, "/ws/agent"), CancellationToken.None);
    await Send(agentSocket, JsonSerializer.Serialize(new { type = "agent.hello", agentId = agent, protocol = "tiya-relay.v1", seq = 1, nonce = Hex(16) }));
    await WaitJson(relayClient, "/health", x => x.GetProperty("connectedAgents").GetInt32() == 1);
    await Check("Agent bearer auth and hello register WebSocket", async () =>
    {
        using var r = await relayClient.GetAsync("/health"); using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("connectedAgents").GetInt32() == 1, "agent not registered");
    });

    var ticket = MakeTicket(ticketKey, "77", "9", agent);
    using var managerSocket = new ClientWebSocket();
    managerSocket.Options.AddSubProtocol("tiya-relay.v1");
    managerSocket.Options.AddSubProtocol("tiya-ticket." + ticket);
    await managerSocket.ConnectAsync(Ws(relayUrl, "/ws/manager/" + agent), CancellationToken.None);
    await WaitJson(relayClient, "/health", x => x.GetProperty("activeManagerSessions").GetInt32() == 1);
    await Check("Signed manager ticket opens authorized session", async () =>
    {
        using var r = await relayClient.GetAsync("/health"); using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        Assert(j.RootElement.GetProperty("activeManagerSessions").GetInt32() == 1, "manager session missing");
    });
    await Check("Manager command is forwarded to agent", async () =>
    {
        await Send(managerSocket, JsonSerializer.Serialize(new { type = "agent.health.request", seq = 1, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var j = JsonDocument.Parse(await Receive(agentSocket, cts.Token));
        Assert(j.RootElement.GetProperty("type").GetString() == "agent.health.request", "wrong message");
        Assert(j.RootElement.GetProperty("seq").GetInt64() > 0, "missing relay sequence");
    });
    await Check("Agent response is broadcast back to manager", async () =>
    {
        await Send(agentSocket, JsonSerializer.Serialize(new { type = "agent.health.response", seq = 2, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var j = JsonDocument.Parse(await Receive(managerSocket, cts.Token));
        Assert(j.RootElement.GetProperty("type").GetString() == "agent.health.response", "wrong return message");
        Assert(j.RootElement.GetProperty("seq").GetInt64() == 2, "agent sequence was not preserved");
    });
    await Check("Manager sequence replay closes the session and stops remote control", async () =>
    {
        await Send(managerSocket, JsonSerializer.Serialize(new { type = "agent.health.request", seq = 1, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closeBuffer = new byte[256];
        var close = await managerSocket.ReceiveAsync(closeBuffer, cts.Token);
        Assert(close.MessageType == WebSocketMessageType.Close, "replayed sequence did not close manager socket");
        await managerSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", CancellationToken.None);
        using var controlStop = JsonDocument.Parse(await Receive(agentSocket, cts.Token));
        using var viewStop = JsonDocument.Parse(await Receive(agentSocket, cts.Token));
        Assert(controlStop.RootElement.GetProperty("type").GetString() == "control.session.stop", "control lease was not stopped");
        Assert(viewStop.RootElement.GetProperty("type").GetString() == "screen.view.stop", "last viewer did not stop screen capture");
        await WaitJson(relayClient, "/health", x => x.GetProperty("activeManagerSessions").GetInt32() == 0);
    });
    await Check("Manager ticket nonce cannot be replayed", async () =>
    {
        using var replay = new ClientWebSocket();
        replay.Options.AddSubProtocol("tiya-relay.v1"); replay.Options.AddSubProtocol("tiya-ticket." + ticket);
        try { await replay.ConnectAsync(Ws(relayUrl, "/ws/manager/" + agent), CancellationToken.None); throw new Exception("replay connected"); }
        catch (WebSocketException) { }
    });
    await Check("Agent sequence replay closes the agent connection", async () =>
    {
        await Send(agentSocket, JsonSerializer.Serialize(new { type = "agent.health.response", seq = 2, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closeBuffer = new byte[256];
        var close = await agentSocket.ReceiveAsync(closeBuffer, cts.Token);
        Assert(close.MessageType == WebSocketMessageType.Close, "replayed sequence did not close agent socket");
        await agentSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", CancellationToken.None);
        await WaitJson(relayClient, "/health", x => x.GetProperty("connectedAgents").GetInt32() == 0);
    });

    Console.WriteLine("SERVICE INTEGRATION: " + passed + " passed, " + failed.Count + " failed");
    foreach (var f in failed) Console.Error.WriteLine("FAIL: " + f);
    return failed.Count == 0 ? 0 : 1;

    async Task Check(string name, Func<Task> test)
    {
        try { await test(); passed++; Console.WriteLine("PASS: " + name); }
        catch (Exception ex) { failed.Add(name + " — " + ex.Message); Console.WriteLine("FAIL: " + name + " — " + ex.Message); }
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("HARNESS ERROR: " + ex);
    return 2;
}
finally
{
    Stop(manager); Stop(relay);
    try { Directory.Delete(temp, true); } catch { }
}

static string FindRoot()
{
    var d = new DirectoryInfo(Environment.CurrentDirectory);
    while (d is not null)
    {
        if (Directory.Exists(Path.Combine(d.FullName, "src", "TiyaPos.ManagerApi"))) return d.FullName;
        d = d.Parent;
    }
    throw new DirectoryNotFoundException("Repository root not found.");
}

static async Task SeedDb(string path)
{
    await using var db = new SqliteConnection("Data Source=" + path); await db.OpenAsync();
    await using var cmd = db.CreateCommand();
    cmd.CommandText = """
      CREATE TABLE app_users(id INTEGER PRIMARY KEY,username TEXT NOT NULL UNIQUE,display_name TEXT NOT NULL,password_hash TEXT NOT NULL,role TEXT NOT NULL,is_active INTEGER NOT NULL DEFAULT 1,failed_attempts INTEGER NOT NULL DEFAULT 0,lock_until TEXT NULL);
      CREATE TABLE audit_log(id INTEGER PRIMARY KEY AUTOINCREMENT,actor TEXT NOT NULL,action TEXT NOT NULL,entity_type TEXT NOT NULL,entity_id TEXT NOT NULL,details_json TEXT NOT NULL);
      """;
    await cmd.ExecuteNonQueryAsync();
    var salt = RandomNumberGenerator.GetBytes(16);
    var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("Tiya-Test-Only!"), salt, 10_000, HashAlgorithmName.SHA256, 32);
    var value = "pbkdf2-sha256$10000$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
    await using var insert = db.CreateCommand();
    insert.CommandText = "INSERT INTO app_users(id,username,display_name,password_hash,role,is_active,failed_attempts) VALUES(1,'manager','Integration Manager',$h,'manager',1,0)";
    insert.Parameters.AddWithValue("$h", value); await insert.ExecuteNonQueryAsync();
    await using var additional = db.CreateCommand();
    additional.CommandText = "INSERT INTO app_users(id,username,display_name,password_hash,role,is_active,failed_attempts,lock_until) VALUES(2,'seller','Integration Seller',$h,'seller',1,0,NULL),(3,'locked','Locked Manager',$h,'manager',1,0,$lock)";
    additional.Parameters.AddWithValue("$h", value);
    additional.Parameters.AddWithValue("$lock", DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
    await additional.ExecuteNonQueryAsync();
}

static Process Start(string root, string project, string cwd, params (string Key, string Value)[] env)
{
    var si = new ProcessStartInfo("dotnet") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    si.ArgumentList.Add("run"); si.ArgumentList.Add("--project"); si.ArgumentList.Add(Path.Combine(root, project.Replace('/', Path.DirectorySeparatorChar)));
    si.ArgumentList.Add("--configuration"); si.ArgumentList.Add("Release"); si.ArgumentList.Add("--no-build"); si.ArgumentList.Add("--no-launch-profile");
    foreach (var pair in env) si.Environment[pair.Key] = pair.Value;
    si.Environment["Logging__LogLevel__Default"] = "Warning";
    var p = new Process { StartInfo = si };
    p.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine("[app] " + e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine("[app] " + e.Data); };
    if (!p.Start()) throw new InvalidOperationException("Failed to start " + project);
    p.BeginOutputReadLine(); p.BeginErrorReadLine(); return p;
}

static async Task Ready(HttpClient c, string path)
{
    var end = DateTime.UtcNow.AddSeconds(35);
    while (DateTime.UtcNow < end)
    {
        try { using var r = await c.GetAsync(path); if (r.IsSuccessStatusCode) return; }
        catch { }
        await Task.Delay(250);
    }
    throw new TimeoutException("Service startup timeout: " + path);
}

static async Task WaitJson(HttpClient c, string path, Func<JsonElement, bool> predicate)
{
    var end = DateTime.UtcNow.AddSeconds(8);
    while (DateTime.UtcNow < end)
    {
        using var r = await c.GetAsync(path);
        if (r.IsSuccessStatusCode) { using var j = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); if (predicate(j.RootElement)) return; }
        await Task.Delay(100);
    }
    throw new TimeoutException("State timeout: " + path);
}

static async Task<string> RefreshCsrf(HttpClient client)
{
    using var response = await client.GetAsync("/api/security/csrf");
    response.EnsureSuccessStatusCode();
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return json.RootElement.GetProperty("requestToken").GetString() ?? throw new InvalidOperationException("Missing antiforgery token.");
}

static HttpRequestMessage Post(string origin, string path, string csrf, object body)
{
    var q = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
    q.Headers.TryAddWithoutValidation("Origin", origin); q.Headers.TryAddWithoutValidation("X-TIYA-CSRF", csrf); return q;
}

static async Task<HttpResponseMessage> Sync(HttpClient c, byte[] key, string manager, long device, bool active, long revision, string nonce, bool corruptSignature = false, long? issuedAt = null)
{
    var time = issuedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var canonical = FormattableString.Invariant($"{manager}|{device}|{(active ? 1 : 0)}|{revision}|{time}|{nonce}");
    var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical));
    if (corruptSignature) signature[0] ^= 0xFF;
    var sig = Convert.ToHexString(signature);
    var q = new HttpRequestMessage(HttpMethod.Post, "/internal/devices/sync")
    { Content = JsonContent.Create(new { managerId = manager, deviceId = device, active, revision, issuedAt = time, nonce }) };
    q.Headers.TryAddWithoutValidation("X-TIYA-Device-Signature", sig); return await c.SendAsync(q);
}

static string MakeTicket(byte[] key, string manager, string device, string agent)
{
    var json = JsonSerializer.Serialize(new { ManagerId = manager, DeviceId = device, AgentId = agent, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeSeconds(), Nonce = Hex(16) });
    var payload = B64Url(Encoding.UTF8.GetBytes(json));
    return payload + "." + B64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload)));
}
static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
static string Hex(int n) => Convert.ToHexString(RandomNumberGenerator.GetBytes(n)).ToLowerInvariant();
static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
static Uri Ws(string origin, string path) => new(origin.Replace("http://", "ws://", StringComparison.Ordinal) + path);
static async Task Send(ClientWebSocket s, string text) => await s.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
static async Task<string> Receive(ClientWebSocket s, CancellationToken ct)
{
    var b = new byte[16 * 1024]; var r = await s.ReceiveAsync(b, ct);
    if (r.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Expected text frame");
    return Encoding.UTF8.GetString(b, 0, r.Count);
}
static void Assert(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
static void Stop(Process? p) { try { if (p is not null && !p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch { } }
