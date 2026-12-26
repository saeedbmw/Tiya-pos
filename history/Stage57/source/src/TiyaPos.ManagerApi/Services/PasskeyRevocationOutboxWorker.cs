using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TiyaPos.ManagerApi;

/// <summary>Durably retries central revocation of manager Passkeys after local revocation.</summary>
internal sealed class PasskeyRevocationOutboxWorker(ILogger<PasskeyRevocationOutboxWorker> logger) : BackgroundService
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable("TIYA_DB_PATH") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIYA", "POS", "tiya-pos.db"),
        Mode = SqliteOpenMode.ReadWrite, Pooling = true
    }.ToString();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(stoppingToken);
            await using var recover = db.CreateCommand();
            recover.CommandText = "UPDATE manager_passkey_sync_outbox SET state='pending',next_attempt_at=$n WHERE state='processing'";
            recover.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
            await recover.ExecuteNonQueryAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        { logger.LogError(ex, "Could not recover the Passkey revocation outbox."); }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var item = await ClaimNextAsync(stoppingToken);
                if (item is null) { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); continue; }
                var delivered = await SendAsync(item.Value, stoppingToken);
                await CompleteAsync(item.Value.Id, item.Value.Attempts, delivered,
                    delivered ? null : "Relay unavailable or rejected the Passkey revocation.", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Passkey revocation outbox cycle failed.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task<(long Id, long CredentialRowId, string ManagerId, string Username, string CredentialId, string PublicKey, string UserHandle, uint SignCount, int Attempts)?> ClaimNextAsync(CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var select = db.CreateCommand(); select.Transaction = (SqliteTransaction)tx;
        select.CommandText = """
            SELECT o.id,c.id,c.manager_user_id,u.username,c.credential_id,c.public_key,c.user_handle,c.sign_count,o.attempts
            FROM manager_passkey_sync_outbox o
            JOIN manager_passkey_credentials c ON c.id=o.credential_row_id
            JOIN app_users u ON u.id=c.manager_user_id AND u.role='manager'
            WHERE o.state='pending' AND o.next_attempt_at<=$n AND c.revoked_at IS NOT NULL
            ORDER BY o.id LIMIT 1
            """;
        select.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
        long id, rowId; string managerId, username, credentialId, publicKey, userHandle; uint counter; int attempts;
        await using (var r = await select.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) { await tx.CommitAsync(ct); return null; }
            id=r.GetInt64(0); rowId=r.GetInt64(1); managerId=r.GetString(2); username=r.GetString(3);
            credentialId=Convert.ToBase64String((byte[])r[4]); publicKey=Convert.ToBase64String((byte[])r[5]);
            userHandle=Convert.ToBase64String((byte[])r[6]); counter=checked((uint)Math.Clamp(r.GetInt64(7),0,uint.MaxValue)); attempts=r.GetInt32(8);
        }
        await using var claim = db.CreateCommand(); claim.Transaction = (SqliteTransaction)tx;
        claim.CommandText = "UPDATE manager_passkey_sync_outbox SET state='processing' WHERE id=$id AND state='pending'";
        claim.Parameters.AddWithValue("$id", id);
        if (await claim.ExecuteNonQueryAsync(ct) != 1) { await tx.RollbackAsync(ct); return null; }
        await tx.CommitAsync(ct);
        return (id,rowId,managerId,username,credentialId,publicKey,userHandle,counter,attempts);
    }

    private static async Task<bool> SendAsync((long Id, long CredentialRowId, string ManagerId, string Username, string CredentialId, string PublicKey, string UserHandle, uint SignCount, int Attempts) item, CancellationToken ct)
    {
        var origin = Environment.GetEnvironmentVariable("TIYA_RELAY_ORIGIN")?.Trim();
        var secretText = Environment.GetEnvironmentVariable("TIYA_RELAY_PASSKEY_SYNC_SECRET")?.Trim();
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(secretText)) return false;
        byte[] secret;
        try { secret = Convert.FromHexString(secretText); } catch { return false; }
        if (secret.Length != 32 || !Uri.TryCreate(origin, UriKind.Absolute, out var relay) || relay.Scheme != "wss") return false;
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var canonical = FormattableString.Invariant($"{item.ManagerId}|{item.Username}|{item.CredentialId}|{item.PublicKey}|{item.UserHandle}|{item.SignCount}|0|{issuedAt}|{nonce}");
        var signature = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(canonical)));
        var httpOrigin = new UriBuilder(relay) { Scheme = "https", Port = relay.IsDefaultPort ? -1 : relay.Port }.Uri;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(httpOrigin, "/internal/passkeys/sync"));
        request.Headers.Add("X-TIYA-Passkey-Signature", signature);
        request.Content = System.Net.Http.Json.JsonContent.Create(new
        {
            managerId=item.ManagerId, username=item.Username, credentialId=item.CredentialId,
            publicKey=item.PublicKey, userHandle=item.UserHandle, signCount=item.SignCount,
            active=false, issuedAt, nonce
        });
        try
        {
            using var response = await client.SendAsync(request, ct);
            // Idempotent central upsert: an already-inactive credential is a successful delivery.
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
            cmd.CommandText = "UPDATE manager_passkey_sync_outbox SET state='sent',sent_at=$n,last_error=NULL WHERE id=$id AND state='processing'";
            cmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
        }
        else
        {
            cmd.CommandText = "UPDATE manager_passkey_sync_outbox SET state='pending',attempts=attempts+1,next_attempt_at=$next,last_error=$e WHERE id=$id AND state='processing'";
            cmd.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.AddSeconds(BackoffSeconds(attempts)).ToString("O"));
            cmd.Parameters.AddWithValue("$e", error ?? "delivery_failed");
        }
        cmd.Parameters.AddWithValue("$id", id); await cmd.ExecuteNonQueryAsync(ct);
    }

    private static int BackoffSeconds(int attempts) => Math.Min(300, 2 << (int)Math.Clamp(attempts, 0, 7));
}
