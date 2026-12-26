using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TiyaPos.RelayAgent.Services;

/// <summary>Strictly allow-listed Windows input injection for a short-lived, HMAC-authorized session.</summary>
internal sealed class RemoteInputService : IDisposable
{
    private readonly byte[] _secret;
    private readonly string _agentId;
    private readonly string _auditPath;
    private string? _sessionId;
    private DateTimeOffset _expiresAt;
    private long _lastCommandSequence;
    private readonly HashSet<ushort> _pressedKeys = new();
    private bool _disposed;

    public bool IsActive => _sessionId is not null && DateTimeOffset.UtcNow < _expiresAt;

    public RemoteInputService(string agentId, string secretHex)
    {
        _agentId = agentId;
        try { _secret = Convert.FromHexString(secretHex); }
        catch (FormatException) { throw new InvalidOperationException("TIYA_REMOTE_CONTROL_SECRET must be 64 hexadecimal characters."); }
        if (_secret.Length != 32) throw new InvalidOperationException("TIYA_REMOTE_CONTROL_SECRET must be exactly 32 bytes (64 hex characters).");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TIYA", "Audit");
        Directory.CreateDirectory(root);
        _auditPath = Path.Combine(root, "remote-control.jsonl");
    }

    public bool Start(string sessionId, long expiresAtUnix, string signature)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 80 || sessionId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return false;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset expiry;
        try { expiry = DateTimeOffset.FromUnixTimeSeconds(expiresAtUnix); } catch { return false; }
        if (expiry <= now || expiry > now.AddMinutes(5) || IsActive) return false;
        var canonical = $"start|{_agentId}|{sessionId}|{expiresAtUnix}";
        if (!Verify(canonical, signature)) return false;
        ReleaseAll();
        _sessionId = sessionId;
        _expiresAt = expiry;
        _lastCommandSequence = 0;
        Audit("session.start", sessionId, "authorized");
        return true;
    }

    public bool Execute(string sessionId, long sequence, long sentAtUnix, string action, string? signature,
        double x = 0, double y = 0, int value = 0, string? key = null)
    {
        if (!IsActive || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal) || sequence <= _lastCommandSequence) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - sentAtUnix) > 30) return false;
        var canonical = FormattableString.Invariant($"cmd|{_agentId}|{sessionId}|{sequence}|{sentAtUnix}|{action}|{x:R}|{y:R}|{value}|{key ?? ""}");
        if (!Verify(canonical, signature)) return false;
        _lastCommandSequence = sequence;

        switch (action)
        {
            case "mouse.move":
                if (!double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1) return Reject("mouse.move");
                var width = GetSystemMetrics(0); var height = GetSystemMetrics(1);
                if (width <= 0 || height <= 0) return Reject(action);
                SendMouse((int)Math.Round(x * (width - 1)), (int)Math.Round(y * (height - 1)), 0);
                break;
            case "mouse.click":
                if (value is not (1 or 2)) return Reject(action);
                SendMouse(0, 0, value == 1 ? 0x0002u | 0x0004u : 0x0008u | 0x0010u);
                break;
            case "mouse.wheel":
                if (value is < -1200 or > 1200 || value == 0) return Reject(action);
                SendMouse(0, 0, 0x0800u, value);
                break;
            case "key.press":
                if (!TryAllowedKey(key, out var vk)) return Reject(action);
                SendKey(vk, false); SendKey(vk, true);
                break;
            case "key.release_all":
                ReleaseAll();
                break;
            default: return Reject("unsupported");
        }
        Audit("input", sessionId, action);
        return true;
    }

    public void Stop(string reason)
    {
        if (_sessionId is null) return;
        var id = _sessionId;
        ReleaseAll();
        _sessionId = null;
        _expiresAt = DateTimeOffset.MinValue;
        Audit("session.stop", id, reason);
    }

    private bool Verify(string canonical, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        byte[] supplied;
        try { supplied = Convert.FromHexString(signature); } catch { return false; }
        var expected = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(canonical));
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static bool TryAllowedKey(string? key, out ushort vk)
    {
        // Deliberately excludes Win/Ctrl/Alt, function keys, shortcuts and arbitrary virtual keys.
        vk = key switch
        {
            "ENTER" => 0x0D, "BACKSPACE" => 0x08, "TAB" => 0x09, "ESC" => 0x1B,
            "SPACE" => 0x20, "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
            "DELETE" => 0x2E, "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
            _ => 0
        };
        if (vk != 0) return true;
        if (key is { Length: 1 } && char.IsAsciiLetterOrDigit(key[0])) { vk = char.ToUpperInvariant(key[0]); return true; }
        return false;
    }

    private void ReleaseAll()
    {
        foreach (var key in _pressedKeys.ToArray()) SendKey(key, true);
        _pressedKeys.Clear();
    }
    private bool Reject(string action) { Audit("input.reject", _sessionId ?? "", action); return false; }
    private void Audit(string type, string session, string detail)
    {
        var line = System.Text.Json.JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, agentId = _agentId, sessionId = session, type, detail });
        lock (_auditPath) File.AppendAllText(_auditPath, line + Environment.NewLine, Encoding.UTF8);
    }
    private static void SendMouse(int x, int y, uint flags, int wheel = 0)
    {
        var input = new INPUT { type = 0, U = new InputUnion { mi = new MOUSEINPUT { dx = x, dy = y, mouseData = unchecked((uint)wheel), dwFlags = flags } } };
        if (SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) != 1) throw new InvalidOperationException("Windows rejected mouse input.");
    }
    private static void SendKey(ushort key, bool up)
    {
        var input = new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = key, dwFlags = up ? 0x0002u : 0u } } };
        if (SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) != 1) throw new InvalidOperationException("Windows rejected keyboard input.");
    }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }
    public void Dispose() { if (_disposed) return; Stop("agent.dispose"); CryptographicOperations.ZeroMemory(_secret); _disposed = true; }
}
