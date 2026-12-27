using TiyaPos.RelayAgent.Services;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var config = RelayAgentConfig.Load();
using var remoteInput = config.RemoteControlEnabled ? new RemoteInputService(config.AgentId, config.RemoteControlSecret!) : null;
using var powerManagement = config.RemotePowerEnabled ? new PowerManagementService(config.AgentId, config.RemotePowerSecret!) : null;
if (!config.Enabled)
{
    Console.WriteLine("TIYA Relay Agent is not configured. Set TIYA_RELAY_URL, TIYA_RELAY_AGENT_ID and TIYA_RELAY_TOKEN.");
    return;
}

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
using var localHttp = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    ConnectTimeout = TimeSpan.FromSeconds(4)
}) { Timeout = TimeSpan.FromSeconds(6) };

Console.WriteLine($"TIYA Relay Agent starting. Agent ID: {config.AgentId}");
var delaySeconds = 2;
while (!shutdown.IsCancellationRequested)
{
    try
    {
        await RunConnectionAsync(config, localHttp, remoteInput, powerManagement, shutdown.Token);
        delaySeconds = 2;
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
    catch (Exception ex)
    {
        remoteInput?.Stop("connection.error");
        ScreenViewIndicator.Hide();
        Console.WriteLine($"Relay connection unavailable ({ex.GetType().Name}). Retry in approximately {delaySeconds}s.");
        var jitter = RandomNumberGenerator.GetInt32(0, Math.Max(2, delaySeconds / 3 + 1));
        try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds + jitter), shutdown.Token); }
        catch (OperationCanceledException) { break; }
        delaySeconds = Math.Min(delaySeconds * 2, 60);
    }
}
Console.WriteLine("TIYA Relay Agent stopped.");

static async Task RunConnectionAsync(RelayAgentConfig config, HttpClient localHttp, RemoteInputService? remoteInput, PowerManagementService? powerManagement, CancellationToken cancellationToken)
{
    using var socket = new ClientWebSocket();
    socket.Options.AddSubProtocol("tiya-relay.v1");
    socket.Options.SetRequestHeader("Authorization", "Bearer " + config.Token);
    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
    await socket.ConnectAsync(config.RelayUri, cancellationToken);
    Console.WriteLine("Secure relay transport connected.");

    long outboundSequence = 0;
    long lastInboundSequence = 0;
    var isViewing = false;
    var hello = new
    {
        type = "agent.hello", seq = ++outboundSequence,
        sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        agentId = config.AgentId, protocol = "tiya-relay.v1",
        nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
        capabilities = new[] { "heartbeat", "health-check", "screen-view", remoteInput is null ? "remote-input-disabled" : "remote-input", powerManagement is null ? "remote-power-disabled" : "remote-power" }
    };
    await SendJsonAsync(socket, hello, cancellationToken);

    while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
    {
        // Application-level watchdog: WebSocket transport keep-alives alone do not prove
        // that the Relay broker is processing TIYA protocol messages.
        using var receiveDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        receiveDeadline.CancelAfter(TimeSpan.FromSeconds(45));
        byte[] payload;
        try { payload = await ReceiveMessageAsync(socket, receiveDeadline.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Relay application heartbeat timed out.");
        }
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("seq", out var seqElement) || !seqElement.TryGetInt64(out var inboundSequence) ||
            !root.TryGetProperty("sentAt", out var timeElement) || !timeElement.TryGetInt64(out var sentAt))
            throw new InvalidDataException("Invalid relay envelope.");
        if (inboundSequence <= lastInboundSequence) throw new InvalidDataException("Replayed or out-of-order relay frame.");
        var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAt;
        if (age > 300 || age < -120) throw new InvalidDataException("Stale relay frame.");
        lastInboundSequence = inboundSequence;

        // Expired remote-control grants must release any held input and remove the
        // local viewing/control indicator even if the broker does not send session.stop.
        if (remoteInput is not null && !remoteInput.IsActive)
        {
            remoteInput.Stop("session.expired");
            if (!isViewing) ScreenViewIndicator.Hide();
        }

        var messageType = typeElement.GetString();
        if (string.IsNullOrWhiteSpace(messageType) || messageType.Length > 64)
            throw new InvalidDataException("Invalid relay message type.");
        switch (messageType)
        {
            case "relay.ping":
                await SendJsonAsync(socket, new { type = "agent.pong", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), echoSeq = inboundSequence }, cancellationToken);
                break;
            case "agent.health.request":
                var health = await GetLocalHealthAsync(localHttp, config.LocalApiUri, cancellationToken);
                await SendJsonAsync(socket, new { type = "agent.health.response", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, status = health }, cancellationToken);
                break;
            case "screen.view.start":
                isViewing = true;
                ScreenViewIndicator.Show();
                await SendJsonAsync(socket, new { type = "agent.screen.view.started", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence }, cancellationToken);
                break;
            case "screen.view.stop":
                isViewing = false;
                if (remoteInput?.IsActive != true) ScreenViewIndicator.Hide();
                await SendJsonAsync(socket, new { type = "agent.screen.view.stopped", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence }, cancellationToken);
                break;
            case "screen.capture.request":
                ScreenViewIndicator.Show();
                var capture = ScreenCaptureService.CapturePrimary();
                await SendJsonAsync(socket, new { type = "agent.screen.frame", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, mime = "image/jpeg", width = capture.Width, height = capture.Height, data = Convert.ToBase64String(capture.Jpeg) }, cancellationToken, 2_100_000);
                break;
            case "control.session.start":
                if (remoteInput is null || !TryString(root, "sessionId", out var startSession) || !TryLong(root, "expiresAt", out var expiresAt) || !TryString(root, "signature", out var startSignature) || !remoteInput.Start(startSession, expiresAt, startSignature))
                    await SendJsonAsync(socket, new { type = "agent.control.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = "invalid_or_unconfigured_control_grant" }, cancellationToken);
                else
                {
                    ScreenViewIndicator.Show();
                    await SendJsonAsync(socket, new { type = "agent.control.started", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence }, cancellationToken);
                }
                break;
            case "control.input":
                if (remoteInput is null || !TryString(root, "sessionId", out var controlSession) || !TryLong(root, "commandSeq", out var commandSeq) || !TryLong(root, "commandAt", out var commandAt) || !TryString(root, "action", out var action) || !TryString(root, "signature", out var commandSignature))
                    await SendJsonAsync(socket, new { type = "agent.control.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = "control_not_configured" }, cancellationToken);
                else
                {
                    var x = root.TryGetProperty("x", out var xEl) && xEl.TryGetDouble(out var xv) ? xv : 0;
                    var y = root.TryGetProperty("y", out var yEl) && yEl.TryGetDouble(out var yv) ? yv : 0;
                    var value = root.TryGetProperty("value", out var vEl) && vEl.TryGetInt32(out var vv) ? vv : 0;
                    var key = TryString(root, "key", out var keyValue) ? keyValue : null;
                    var accepted = remoteInput.Execute(controlSession, commandSeq, commandAt, action, commandSignature, x, y, value, key);
                    await SendJsonAsync(socket, new { type = accepted ? "agent.control.ack" : "agent.control.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = accepted ? "accepted" : "invalid_or_expired_command" }, cancellationToken);
                }
                break;
            case "control.session.stop":
                remoteInput?.Stop("relay.stop");
                if (!isViewing) ScreenViewIndicator.Hide();
                await SendJsonAsync(socket, new { type = "agent.control.stopped", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence }, cancellationToken);
                break;
            case "power.request":
                if (powerManagement is null || !TryString(root, "requestId", out var powerRequestId) || !TryString(root, "action", out var powerAction) || !TryLong(root, "issuedAt", out var powerIssuedAt) || !TryString(root, "signature", out var powerSignature) || !root.TryGetProperty("delaySeconds", out var delayElement) || !delayElement.TryGetInt32(out var delaySeconds))
                    await SendJsonAsync(socket, new { type = "agent.power.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = "power_not_configured_or_invalid" }, cancellationToken);
                else
                {
                    var localHealth = await GetLocalHealthAsync(localHttp, config.LocalApiUri, cancellationToken);
                    var accepted = localHealth == "online" && powerManagement.Request(powerRequestId, powerAction, powerIssuedAt, delaySeconds, powerSignature);
                    await SendJsonAsync(socket, new { type = accepted ? "agent.power.scheduled" : "agent.power.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, requestId = powerRequestId, delaySeconds = accepted ? delaySeconds : 0, code = localHealth == "online" ? (accepted ? "scheduled" : "request_rejected") : "pos_api_unavailable" }, cancellationToken);
                }
                break;
            case "power.cancel":
                if (powerManagement is null || !TryString(root, "requestId", out var cancelRequestId) || !TryLong(root, "issuedAt", out var cancelIssuedAt) || !TryString(root, "signature", out var cancelSignature))
                    await SendJsonAsync(socket, new { type = "agent.power.cancel.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = "power_not_configured_or_invalid" }, cancellationToken);
                else
                {
                    var cancelled = powerManagement.Cancel(cancelRequestId, cancelIssuedAt, cancelSignature);
                    await SendJsonAsync(socket, new { type = cancelled ? "agent.power.cancelled" : "agent.power.cancel.denied", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, requestId = cancelRequestId }, cancellationToken);
                }
                break;
            default:
                await SendJsonAsync(socket, new { type = "agent.error", seq = ++outboundSequence, sentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), requestSeq = inboundSequence, code = "unsupported_message" }, cancellationToken);
                break;
        }
    }
    ScreenViewIndicator.Hide();
    remoteInput?.Stop("relay.disconnected");
    throw new WebSocketException("Relay socket closed.");
}

static bool TryString(JsonElement root, string name, out string value)
{
    value = "";
    if (!root.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String) return false;
    value = item.GetString() ?? "";
    return value.Length > 0 && value.Length <= 256;
}
static bool TryLong(JsonElement root, string name, out long value)
{
    value = 0;
    return root.TryGetProperty(name, out var item) && item.TryGetInt64(out value);
}

static async Task<string> GetLocalHealthAsync(HttpClient client, Uri localApi, CancellationToken cancellationToken)
{
    try
    {
        using var response = await client.GetAsync(new Uri(localApi, "/api/health"), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.IsSuccessStatusCode ? "online" : "unavailable";
    }
    catch (HttpRequestException) { return "unavailable"; }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return "unavailable"; }
}

static async Task SendJsonAsync(ClientWebSocket socket, object value, CancellationToken cancellationToken, int maxBytes = 16 * 1024)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
    if (bytes.Length > maxBytes) throw new InvalidDataException("Outbound frame exceeds limit.");
    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
}

static async Task<byte[]> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
{
    const int maxBytes = 64 * 1024;
    var buffer = new byte[8192];
    using var output = new MemoryStream();
    WebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Relay requested close.");
        if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Only JSON text frames are accepted in protocol v1.");
        if (output.Length + result.Count > maxBytes) throw new InvalidDataException("Inbound frame exceeds limit.");
        output.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);
    return output.ToArray();
}

sealed record RelayAgentConfig(Uri RelayUri, Uri LocalApiUri, string AgentId, string Token, bool Enabled, string? RemoteControlSecret, string? RemotePowerSecret)
{
    public bool RemoteControlEnabled => !string.IsNullOrEmpty(RemoteControlSecret);
    public bool RemotePowerEnabled => !string.IsNullOrEmpty(RemotePowerSecret);

    public static RelayAgentConfig Load()
    {
        var relayText = Environment.GetEnvironmentVariable("TIYA_RELAY_URL")?.Trim();
        var agentId = Environment.GetEnvironmentVariable("TIYA_RELAY_AGENT_ID")?.Trim() ?? "";
        var token = Environment.GetEnvironmentVariable("TIYA_RELAY_TOKEN") ?? "";
        var localText = Environment.GetEnvironmentVariable("TIYA_LOCAL_API_URL")?.Trim() ?? "http://127.0.0.1:5187";
        if (string.IsNullOrWhiteSpace(relayText) || string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(token))
            return new(new Uri("wss://invalid.invalid"), new Uri("http://127.0.0.1:5187"), agentId, token, false, null, null);
        if (token.Length < 32) throw new InvalidOperationException("TIYA_RELAY_TOKEN must contain at least 32 characters.");
        if (agentId.Length is < 3 or > 80 || agentId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            throw new InvalidOperationException("TIYA_RELAY_AGENT_ID must be 3-80 ASCII letters, digits, hyphens or underscores.");
        if (!Uri.TryCreate(relayText, UriKind.Absolute, out var relay) || relay.Scheme is not ("wss" or "ws") ||
            !string.IsNullOrEmpty(relay.UserInfo) || !string.IsNullOrEmpty(relay.Query) || !string.IsNullOrEmpty(relay.Fragment))
            throw new InvalidOperationException("TIYA_RELAY_URL must be an absolute WSS endpoint without user info, query or fragment.");
        var localDevWs = relay.Scheme == "ws" && (relay.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || relay.Host == "127.0.0.1");
        if (relay.Scheme != "wss" && !localDevWs) throw new InvalidOperationException("Unencrypted relay transport is permitted only on localhost for development.");
        if (!Uri.TryCreate(localText, UriKind.Absolute, out var local) || local.Scheme is not ("http" or "https") ||
            !(IPAddress.TryParse(local.Host, out var ip) && IPAddress.IsLoopback(ip)) && !local.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("TIYA_LOCAL_API_URL must point to a loopback address only.");
        var controlSecret = Environment.GetEnvironmentVariable("TIYA_REMOTE_CONTROL_SECRET")?.Trim();
        if (!string.IsNullOrEmpty(controlSecret) && (controlSecret.Length != 64 || controlSecret.Any(c => !Uri.IsHexDigit(c))))
            throw new InvalidOperationException("TIYA_REMOTE_CONTROL_SECRET must be exactly 64 hexadecimal characters (32 random bytes).");
        var powerSecret = Environment.GetEnvironmentVariable("TIYA_REMOTE_POWER_SECRET")?.Trim();
        if (!string.IsNullOrEmpty(powerSecret) && (powerSecret.Length != 64 || powerSecret.Any(c => !Uri.IsHexDigit(c))))
            throw new InvalidOperationException("TIYA_REMOTE_POWER_SECRET must be exactly 64 hexadecimal characters (32 random bytes).");
        return new(relay, local, agentId, token, true, controlSecret, powerSecret);
    }
}
