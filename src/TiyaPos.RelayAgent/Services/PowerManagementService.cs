using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TiyaPos.RelayAgent.Services;

/// <summary>Opt-in, signed and delayed Windows shutdown/restart. Power-on is intentionally not attempted by a powered-off agent.</summary>
internal sealed class PowerManagementService : IDisposable
{
    private readonly byte[] _secret;
    private readonly string _agentId;
    private readonly string _auditPath;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRequest = DateTimeOffset.MinValue;
    private string? _scheduledRequestId;

    public PowerManagementService(string agentId, string secretHex)
    {
        _agentId = agentId;
        try { _secret = Convert.FromHexString(secretHex); }
        catch (FormatException) { throw new InvalidOperationException("TIYA_REMOTE_POWER_SECRET must be 64 hexadecimal characters."); }
        if (_secret.Length != 32) throw new InvalidOperationException("TIYA_REMOTE_POWER_SECRET must be exactly 32 bytes.");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TIYA", "Audit");
        Directory.CreateDirectory(root);
        _auditPath = Path.Combine(root, "remote-power.jsonl");
    }

    public bool Request(string requestId, string action, long issuedAt, int delaySeconds, string signature)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return Reject(requestId, "not_interactive_windows");
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 80 || requestId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return Reject(requestId, "invalid_id");
        if (action is not ("shutdown" or "restart")) return Reject(requestId, "unsupported_action");
        var now = DateTimeOffset.UtcNow;
        if (Math.Abs(now.ToUnixTimeSeconds() - issuedAt) > 30) return Reject(requestId, "stale_request");
        if (delaySeconds is < 60 or > 900) return Reject(requestId, "delay_out_of_range");
        if (_seen.Contains(requestId) || now - _lastRequest < TimeSpan.FromMinutes(2)) return Reject(requestId, "replay_or_rate_limited");
        var canonical = FormattableString.Invariant($"power|{_agentId}|{requestId}|{action}|{issuedAt}|{delaySeconds}");
        if (!Verify(canonical, signature)) return Reject(requestId, "invalid_signature");

        // shutdown.exe delay allows the desktop app and Windows session to process normal shutdown notifications.
        var args = action == "shutdown" ? $"/s /t {delaySeconds} /c \"TIYA: manager-authorized shutdown\"" : $"/r /t {delaySeconds} /c \"TIYA: manager-authorized restart\"";
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), args) { UseShellExecute = false, CreateNoWindow = true });
            if (process is null) return Reject(requestId, "shutdown_process_failed");
            _seen.Add(requestId);
            if (_seen.Count > 512) _seen.Clear();
            _lastRequest = now;
            _scheduledRequestId = requestId;
            Audit("power.schedule", requestId, $"{action};delay={delaySeconds}");
            return true;
        }
        catch (Exception ex) { Audit("power.error", requestId, ex.GetType().Name); return false; }
    }

    public bool Cancel(string requestId, long issuedAt, string signature)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return Reject(requestId, "not_interactive_windows");
        var now = DateTimeOffset.UtcNow;
        if (Math.Abs(now.ToUnixTimeSeconds() - issuedAt) > 30) return Reject(requestId, "stale_request");
        if (!string.Equals(_scheduledRequestId, requestId, StringComparison.Ordinal)) return Reject(requestId, "no_matching_scheduled_request");
        var canonical = FormattableString.Invariant($"power-cancel|{_agentId}|{requestId}|{issuedAt}");
        if (!Verify(canonical, signature)) return Reject(requestId, "invalid_signature");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/a") { UseShellExecute = false, CreateNoWindow = true });
            if (process is null) return false;
            _scheduledRequestId = null;
            Audit("power.cancel", requestId, "manager_cancelled");
            return true;
        }
        catch (Exception ex) { Audit("power.error", requestId, ex.GetType().Name); return false; }
    }

    private bool Verify(string canonical, string signature)
    {
        byte[] supplied;
        try { supplied = Convert.FromHexString(signature); } catch { return false; }
        var expected = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(canonical));
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }
    private bool Reject(string id, string reason) { Audit("power.reject", id ?? "", reason); return false; }
    private void Audit(string type, string id, string detail)
    {
        var line = JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, agentId = _agentId, requestId = id, type, detail });
        lock (_auditPath) File.AppendAllText(_auditPath, line + Environment.NewLine, Encoding.UTF8);
    }
    public void Dispose() => CryptographicOperations.ZeroMemory(_secret);
}
