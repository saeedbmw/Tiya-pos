using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TiyaPos.ManagerApi;

/// <summary>Durable, retrying delivery of device authorization changes to the central Relay.</summary>
internal sealed class DeviceAuthorizationOutboxWorker(ILogger<DeviceAuthorizationOutboxWorker> logger) : BackgroundService
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable("TIYA_DB_PATH") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIYA", "POS", "tiya-pos.db"),
        Mode = SqliteOpenMode.ReadWrite, Pooling = true
    }.ToString();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Recover rows claimed by a previous process that stopped before completing delivery.
        try
        {
            await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(stoppingToken);
            await using var recover = db.CreateCommand();
            recover.CommandText = "UPDATE manager_device_sync_outbox SET state='pending',next_attempt_at=$n WHERE state='processing'";
            recover.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
            await recover.ExecuteNonQueryAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        { logger.LogError(ex, "Could not recover the device authorization outbox."); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var item = await ClaimNextAsync(stoppingToken);
                if (item is null) { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); continue; }
                var delivered = await SendAsync(item.Value, stoppingToken);
                await CompleteAsync(item.Value.Id, item.Value.Attempts, delivered, delivered ? null : "Relay unavailable or rejected the sync request.", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Device authorization outbox cycle failed.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task<(long Id, long DeviceId, string ManagerId, bool Active, long Revision, int Attempts)?> ClaimNextAsync(CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var select = db.CreateCommand(); select.Transaction = (SqliteTransaction)tx;
        select.CommandText = "SELECT id,device_id,manager_id,is_active,revision,attempts FROM manager_device_sync_outbox WHERE state='pending' AND next_attempt_at<=$n ORDER BY id LIMIT 1";
        select.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
        long id, deviceId, revision; string managerId; bool active; int attempts;
        await using (var r = await select.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) { await tx.CommitAsync(ct); return null; }
            id = r.GetInt64(0); deviceId = r.GetInt64(1); managerId = r.GetString(2); active = r.GetInt32(3) == 1; revision = r.GetInt64(4); attempts = r.GetInt32(5);
        }
        await using var claim = db.CreateCommand(); claim.Transaction = (SqliteTransaction)tx;
        claim.CommandText = "UPDATE manager_device_sync_outbox SET state='processing' WHERE id=$id AND state='pending'";
        claim.Parameters.AddWithValue("$id", id);
        if (await claim.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return (id, deviceId, managerId, active, revision, attempts);
    }

    private static async Task<bool> SendAsync((long Id, long DeviceId, string ManagerId, bool Active, long Revision, int Attempts) item, CancellationToken ct)
    {
        var origin = Environment.GetEnvironmentVariable("TIYA_RELAY_ORIGIN")?.Trim();
        var secretText = Environment.GetEnvironmentVariable("TIYA_RELAY_DEVICE_SYNC_SECRET")?.Trim();
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(secretText)) return false;
        byte[] secret;
        try { secret = Convert.FromHexString(secretText); } catch { return false; }
        if (secret.Length != 32 || !Uri.TryCreate(origin, UriKind.Absolute, out var relay) || relay.Scheme != "wss") return false;
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var signed = FormattableString.Invariant($"{item.ManagerId}|{item.DeviceId}|{(item.Active ? 1 : 0)}|{item.Revision}|{issuedAt}|{nonce}");
        var signature = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(signed)));
        var httpOrigin = new UriBuilder(relay) { Scheme = "https", Port = relay.IsDefaultPort ? -1 : relay.Port }.Uri;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(httpOrigin, "/internal/devices/sync"));
        request.Headers.Add("X-TIYA-Device-Signature", signature);
        request.Content = System.Net.Http.Json.JsonContent.Create(new { managerId = item.ManagerId, deviceId = item.DeviceId, active = item.Active, revision = item.Revision, issuedAt, nonce });
        try
        {
            using var response = await client.SendAsync(request, ct);
            // A 409 means Relay already holds a newer revision; the queued revision is obsolete.
            return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.Conflict;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }

    private async Task CompleteAsync(long id, int attempts, bool delivered, string? error, CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        if (delivered)
        {
            cmd.CommandText = "UPDATE manager_device_sync_outbox SET state='sent',sent_at=$n,last_error=NULL WHERE id=$id AND state='processing'";
            cmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
        }
        else
        {
            cmd.CommandText = "UPDATE manager_device_sync_outbox SET state='pending',attempts=attempts+1,next_attempt_at=$next,last_error=$e WHERE id=$id AND state='processing'";
            cmd.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddSeconds(BackoffSeconds(attempts)).ToString("O"));
            cmd.Parameters.AddWithValue("$e", error ?? "delivery_failed");
        }
        cmd.Parameters.AddWithValue("$id", id); await cmd.ExecuteNonQueryAsync(ct);
    }

    private static int BackoffSeconds(int attempts)
    {
        // Exponential retry is bounded; it never silently dead-letters a revocation.
        return Math.Min(300, 2 << (int)Math.Clamp(attempts, 0, 7));
    }
}
