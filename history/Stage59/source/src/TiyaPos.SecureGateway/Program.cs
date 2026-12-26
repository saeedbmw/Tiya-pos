using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var certPath = Environment.GetEnvironmentVariable("TIYA_GATEWAY_CERT_PATH");
var certPassword = Environment.GetEnvironmentVariable("TIYA_GATEWAY_CERT_PASSWORD");
var publicHosts = (Environment.GetEnvironmentVariable("TIYA_GATEWAY_ALLOWED_HOSTS") ?? "")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(x => x.Trim().TrimEnd('.').ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
if (string.IsNullOrWhiteSpace(certPath) || !File.Exists(certPath))
    throw new InvalidOperationException("TIYA_GATEWAY_CERT_PATH must point to an installed TLS certificate PFX.");
if (publicHosts.Count == 0 || publicHosts.Any(x => x.Length > 253 || x.Contains('/') || x.Contains(':') || x.Contains('*')))
    throw new InvalidOperationException("TIYA_GATEWAY_ALLOWED_HOSTS must contain exact hostnames separated by semicolons.");
var upstreamText = Environment.GetEnvironmentVariable("TIYA_GATEWAY_UPSTREAM") ?? "http://127.0.0.1:5187";
if (!Uri.TryCreate(upstreamText, UriKind.Absolute, out var upstream) || upstream.Scheme != "http" ||
    !IPAddress.TryParse(upstream.Host, out var upstreamIp) || !IPAddress.IsLoopback(upstreamIp) ||
    upstream.AbsolutePath != "/" || !string.IsNullOrEmpty(upstream.Query) || !string.IsNullOrEmpty(upstream.Fragment))
    throw new InvalidOperationException("TIYA_GATEWAY_UPSTREAM must be a loopback HTTP origin only.");
var port = int.TryParse(Environment.GetEnvironmentVariable("TIYA_GATEWAY_PORT"), out var configuredPort) && configuredPort is >= 1 and <= 65535 ? configuredPort : 8443;
var bindAddress = Environment.GetEnvironmentVariable("TIYA_GATEWAY_BIND_IP") ?? "0.0.0.0";
if (!IPAddress.TryParse(bindAddress, out var bindIp)) throw new InvalidOperationException("TIYA_GATEWAY_BIND_IP must be an IP address.");

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 2_200_000;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
    options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(90);
    options.Listen(bindIp, port, listen => listen.UseHttps(certPath, certPassword, https =>
        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13));
});
builder.Services.AddHttpClient("manager-api", client =>
{
    client.BaseAddress = upstream;
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(5),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
                AutoReplenishment = true
            }));
});
var app = builder.Build();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    context.Response.Headers["Cache-Control"] = "no-store";
    if (!context.Request.IsHttps)
    { context.Response.StatusCode = StatusCodes.Status400BadRequest; await context.Response.WriteAsync("HTTPS_REQUIRED"); return; }
    var host = context.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
    if (!publicHosts.Contains(host))
    { context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest; return; }
    if (context.WebSockets.IsWebSocketRequest || context.Request.Headers.ContainsKey("Upgrade"))
    { context.Response.StatusCode = StatusCodes.Status400BadRequest; await context.Response.WriteAsync("WEBSOCKET_NOT_SUPPORTED_ON_MANAGER_GATEWAY"); return; }
    if (context.Request.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS"))
    { context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed; return; }
    var origin = context.Request.Headers["Origin"].ToString();
    if (!string.IsNullOrEmpty(origin))
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed) || parsed.Scheme != "https" ||
            !string.Equals(parsed.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    }
    await next();
});

app.Map("/{**path}", async (HttpContext context, IHttpClientFactory factory) =>
{
    var client = factory.CreateClient("manager-api");
    var target = new Uri(upstream, (context.Request.Path.Value ?? "/") + (context.Request.QueryString.Value ?? ""));
    using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
    if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        request.Content = new StreamContent(context.Request.Body);

    foreach (var header in context.Request.Headers)
    {
        if (IsHopByHop(header.Key) || header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
            header.Key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) continue;
        if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
    }
    request.Headers.Host = context.Request.Host.Value;
    request.Headers.Remove("X-Forwarded-Proto");
    request.Headers.Remove("X-Forwarded-Host");
    request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
    request.Headers.TryAddWithoutValidation("X-Forwarded-Host", context.Request.Host.Value);

    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
    context.Response.StatusCode = (int)response.StatusCode;
    foreach (var header in response.Headers)
        if (!IsHopByHop(header.Key) && !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            context.Response.Headers[header.Key] = header.Value.ToArray();
    foreach (var header in response.Content.Headers)
        if (!IsHopByHop(header.Key) && !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            context.Response.Headers[header.Key] = header.Value.ToArray();
    context.Response.Headers.Remove("transfer-encoding");
    await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
});

app.MapGet("/gateway-health", () => Results.Ok(new { status = "online", service = "TIYA Secure Gateway", transport = "https", upstream = "loopback" }));
app.Run();

static bool IsHopByHop(string name) => name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("TE", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Trailer", StringComparison.OrdinalIgnoreCase) || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);
