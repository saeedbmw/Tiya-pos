using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using WebPush;

namespace TiyaPos.ManagerApi;

internal static class PushSenderConfiguration
{
    internal static string? PublicKey => Environment.GetEnvironmentVariable("TIYA_VAPID_PUBLIC_KEY")?.Trim();
    internal static string? PrivateKey => Environment.GetEnvironmentVariable("TIYA_VAPID_PRIVATE_KEY")?.Trim();
    internal static string? Subject => Environment.GetEnvironmentVariable("TIYA_VAPID_SUBJECT")?.Trim();
    internal static bool IsConfigured
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PublicKey) || string.IsNullOrWhiteSpace(PrivateKey) ||
                string.IsNullOrWhiteSpace(Subject) || !Subject.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return false;
            try { return Decode(PublicKey).Length == 65 && Decode(PrivateKey).Length == 32; }
            catch { return false; }
        }
    }
    private static byte[] Decode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized += new string('=', (4 - normalized.Length % 4) % 4);
        return Convert.FromBase64String(normalized);
    }
}

internal sealed class PushDeliveryWorker(ILogger<PushDeliveryWorker> logger) : BackgroundService
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable("TIYA_DB_PATH") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIYA", "POS", "tiya-pos.db"),
        Mode = SqliteOpenMode.ReadWrite, Pooling = true
    }.ToString();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Never start delivery until all server-side VAPID secrets are provisioned.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (PushSenderConfiguration.IsConfigured)
                {
                    await SyncAuditNotifications(stoppingToken);
                    await EnqueueNewNotifications(stoppingToken);
                    await EnqueueDailyDigests(stoppingToken);
                    await DeliverDue(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "TIYA Push worker iteration failed; queued items remain durable."); }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    private async Task SyncAuditNotifications(CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        var pending = new List<(long id, string actor, string action, string entity, string? entityId, string created)>();
        await using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT id,actor,action,entity_type,entity_id,created_at FROM audit_log WHERE id NOT IN (SELECT source_audit_id FROM manager_notifications) ORDER BY id LIMIT 250";
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) pending.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5)));
        }
        foreach (var item in pending)
        {
            var mapped = Classify(item.action);
            await using var insert = db.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO manager_notifications(source_audit_id,category,severity,title,actor,entity_type,entity_id,created_at) VALUES($id,$c,$s,$t,$a,$e,$ei,$d)";
            insert.Parameters.AddWithValue("$id", item.id); insert.Parameters.AddWithValue("$c", mapped.category); insert.Parameters.AddWithValue("$s", mapped.severity);
            insert.Parameters.AddWithValue("$t", mapped.title); insert.Parameters.AddWithValue("$a", item.actor); insert.Parameters.AddWithValue("$e", item.entity);
            insert.Parameters.AddWithValue("$ei", (object?)item.entityId ?? DBNull.Value); insert.Parameters.AddWithValue("$d", item.created); await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static (string category, string severity, string title) Classify(string action)
    {
        if (action.StartsWith("sale.") || action.StartsWith("sales_return."))
            return ("sales", action == "sale.cancelled" ? "high" : "normal", action switch { "sale.created" => "ثبت فروش جدید", "sale.cancelled" => "لغو فاکتور فروش", "sales_return.created" => "ثبت مرجوعی", _ => "رویداد فروش" });
        if (action.StartsWith("inventory.") || action.StartsWith("purchase."))
            return ("inventory", "normal", "رویداد انبار یا خرید");
        if (action.StartsWith("auth.") || action.Contains("device", StringComparison.OrdinalIgnoreCase))
            return ("security", "high", "رویداد امنیتی");
        if (action.StartsWith("expense.") || action.StartsWith("supplier_payment."))
            return ("finance", "normal", "رویداد مالی");
        return ("system", "low", "رویداد جدید سیستم");
    }

    private async Task EnqueueNewNotifications(CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
          INSERT OR IGNORE INTO manager_push_outbox(manager_user_id,notification_id,payload,state,attempts,next_attempt_at,created_at)
          SELECT u.id,n.id,
                 json_object('title',n.title,'body',CASE n.severity WHEN 'high' THEN 'هشدار مهم در فروشگاه ثبت شده است.' ELSE 'رویداد جدیدی در فروشگاه ثبت شده است.' END,
                             'severity',n.severity,'url','/','tag','tiya-notification-'||n.id),
                 'pending',0,$now,$now
          FROM manager_notifications n CROSS JOIN (SELECT DISTINCT manager_user_id AS id FROM manager_push_subscriptions WHERE revoked_at IS NULL) u
          LEFT JOIN manager_notification_preferences p ON p.manager_user_id=u.id AND p.category=n.category
          WHERE COALESCE(p.enabled,1)=1
            AND (CASE n.severity WHEN 'high' THEN 3 WHEN 'normal' THEN 2 ELSE 1 END) >=
                (CASE COALESCE(p.minimum_severity,'normal') WHEN 'high' THEN 3 WHEN 'normal' THEN 2 ELSE 1 END)
            AND NOT EXISTS(SELECT 1 FROM manager_notification_reads rr WHERE rr.notification_id=n.id AND rr.manager_user_id=u.id)
          """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task EnqueueDailyDigests(CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        var managers = new List<(string id, string time)>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT s.manager_user_id,s.digest_time FROM manager_notification_schedule s JOIN manager_push_subscriptions p ON p.manager_user_id=s.manager_user_id AND p.revoked_at IS NULL WHERE s.daily_digest_enabled=1";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) managers.Add((r.GetString(0), r.GetString(1)));
        }
        foreach (var manager in managers)
        {
            var localNow = ManagerLocalNow();
            if (!TimeOnly.TryParseExact(manager.time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var target) || TimeOnly.FromDateTime(localNow) < target) continue;
            var day = DateOnly.FromDateTime(localNow).ToString("yyyy-MM-dd");
            await using var tx = await db.BeginTransactionAsync(ct);
            await using var once = db.CreateCommand(); once.Transaction = (SqliteTransaction)tx;
            once.CommandText = "INSERT OR IGNORE INTO manager_push_digest_runs(manager_user_id,local_date,created_at) VALUES($u,$d,$n)";
            once.Parameters.AddWithValue("$u", manager.id); once.Parameters.AddWithValue("$d", day); once.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O"));
            if (await once.ExecuteNonQueryAsync(ct) == 1)
            {
                await using var count = db.CreateCommand(); count.Transaction = (SqliteTransaction)tx;
                count.CommandText = "SELECT COUNT(*),SUM(CASE WHEN severity='high' THEN 1 ELSE 0 END) FROM manager_notifications WHERE created_at >= $since";
                count.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.AddHours(-24).ToString("O"));
                await using var r = await count.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
                var total = r.GetInt64(0); var urgent = r.IsDBNull(1) ? 0 : r.GetInt64(1); await r.DisposeAsync();
                var payload = JsonSerializer.Serialize(new { title = "خلاصه روزانه TIYA", body = $"در ۲۴ ساعت گذشته {total} رویداد ثبت شده؛ هشدار مهم: {urgent}.", url = "/", tag = "tiya-digest-" + day });
                var syntheticId = -long.Parse(localNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
                await using var add = db.CreateCommand(); add.Transaction = (SqliteTransaction)tx;
                add.CommandText = "INSERT OR IGNORE INTO manager_push_outbox(manager_user_id,notification_id,payload,state,attempts,next_attempt_at,created_at) VALUES($u,$id,$p,'pending',0,$n,$n)";
                add.Parameters.AddWithValue("$u", manager.id); add.Parameters.AddWithValue("$id", syntheticId); add.Parameters.AddWithValue("$p", payload); add.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); await add.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
    }

    private static DateTime ManagerLocalNow()
    {
        var id = Environment.GetEnvironmentVariable("TIYA_MANAGER_TIME_ZONE") ?? "Asia/Tehran";
        try { return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(id)).DateTime; }
        catch { return DateTime.UtcNow; }
    }

    private async Task<bool> IsQuietHours(string managerId, CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT quiet_start,quiet_end FROM manager_notification_schedule WHERE manager_user_id=$u";
        cmd.Parameters.AddWithValue("$u", managerId); await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return false;
        if (!TimeOnly.TryParseExact(r.GetString(0), "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(r.GetString(1), "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var end)) return false;
        var now = TimeOnly.FromDateTime(ManagerLocalNow());
        return start < end ? now >= start && now < end : start > end && (now >= start || now < end);
    }

    private async Task DeliverDue(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var batch = new List<OutboxItem>();
        await using (var db = new SqliteConnection(_connectionString))
        {
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(ct);
            // Recover claims left behind by a process crash. Delivery is at-least-once;
            // stable notification tags make duplicate browser notifications replace each other.
            await using (var recover = db.CreateCommand())
            {
                recover.Transaction = (SqliteTransaction)tx;
                recover.CommandText = "UPDATE manager_push_outbox SET state='pending' WHERE state='processing'";
                await recover.ExecuteNonQueryAsync(ct);
            }
            await using var cmd = db.CreateCommand(); cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "SELECT id,manager_user_id,payload,attempts FROM manager_push_outbox WHERE state='pending' AND next_attempt_at <= $n ORDER BY id LIMIT 25";
            cmd.Parameters.AddWithValue("$n", now);
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) batch.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3)));
            foreach (var item in batch)
            {
                await using var claim = db.CreateCommand(); claim.Transaction = (SqliteTransaction)tx;
                claim.CommandText = "UPDATE manager_push_outbox SET state='processing' WHERE id=$id AND state='pending'";
                claim.Parameters.AddWithValue("$id", item.Id); await claim.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        foreach (var item in batch) await DeliverOne(item, ct);
    }

    private async Task DeliverOne(OutboxItem item, CancellationToken ct)
    {
        try
        {
            using var payloadDoc = JsonDocument.Parse(item.Payload);
            var severity = payloadDoc.RootElement.TryGetProperty("severity", out var severityElement) ? severityElement.GetString() : "normal";
            // High-severity alerts bypass quiet hours; routine notifications are deferred.
            if (severity != "high" && await IsQuietHours(item.ManagerId, ct))
            {
                await using var quietDb = new SqliteConnection(_connectionString); await quietDb.OpenAsync(ct);
                await using var quietCmd = quietDb.CreateCommand(); quietCmd.CommandText = "UPDATE manager_push_outbox SET state='pending',next_attempt_at=$n WHERE id=$id";
                quietCmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.AddMinutes(5).ToString("O")); quietCmd.Parameters.AddWithValue("$id", item.Id); await quietCmd.ExecuteNonQueryAsync(ct); return;
            }
            var subscriptions = await LoadSubscriptions(item.ManagerId, ct);
            if (subscriptions.Count == 0)
            {
                await Complete(item.Id, "dead", "no_active_subscriptions", ct);
                return;
            }
            var vapid = new VapidDetails(PushSenderConfiguration.Subject!, PushSenderConfiguration.PublicKey!, PushSenderConfiguration.PrivateKey!);
            var client = new WebPushClient();
            var delivered = 0;
            Exception? transientFailure = null;
            foreach (var encrypted in subscriptions)
            {
                string? endpoint = null;
                try
                {
                    var json = DecryptSubscription(encrypted);
                    using var doc = JsonDocument.Parse(json); var root = doc.RootElement;
                    endpoint = root.GetProperty("endpoint").GetString();
                    var keys = root.GetProperty("keys");
                    var p256dh = keys.TryGetProperty("p256dh", out var pLow) ? pLow.GetString() : keys.GetProperty("P256dh").GetString();
                    var auth = keys.TryGetProperty("auth", out var aLow) ? aLow.GetString() : keys.GetProperty("Auth").GetString();
                    var sub = new PushSubscription(endpoint!, p256dh!, auth!);
                    await client.SendNotificationAsync(sub, item.Payload, vapid);
                    delivered++;
                }
                catch (WebPushException ex) when ((int)ex.StatusCode == 404 || (int)ex.StatusCode == 410)
                {
                    if (!string.IsNullOrWhiteSpace(endpoint)) await RevokeSubscription(endpoint, ct);
                }
                catch (Exception ex)
                {
                    // Continue with other devices; never log exception text because it may contain an endpoint URL.
                    transientFailure ??= ex;
                }
            }
            if (delivered > 0)
            {
                // One successful device is sufficient to complete this manager-level notification.
                // A failed secondary device remains visible through the retry/error diagnostics only if no device succeeds.
                await Complete(item.Id, "sent", null, ct);
                return;
            }
            if (transientFailure is not null) throw transientFailure;
            await Complete(item.Id, "dead", "no_active_subscriptions", ct);
        }
        catch (Exception ex)
        {
            var attempts = item.Attempts + 1;
            var dead = attempts >= 8;
            var delay = TimeSpan.FromSeconds(Math.Min(3600, 15 * Math.Pow(2, Math.Min(attempts, 8))));
            await Retry(item.Id, attempts, dead, DateTimeOffset.UtcNow.Add(delay), ex.GetType().Name, ct);
            // Avoid exception messages: HTTP clients can include subscription endpoint URLs in them.
            logger.LogWarning("Push delivery failed for outbox item {OutboxId}; attempt {Attempt}; error type {ErrorType}.", item.Id, attempts, ex.GetType().Name);
        }
    }

    private async Task<List<string>> LoadSubscriptions(string managerId, CancellationToken ct)
    {
        var result = new List<string>();
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT encrypted_payload FROM manager_push_subscriptions WHERE manager_user_id=$u AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("$u", managerId);
        await using var r = await cmd.ExecuteReaderAsync(ct); while (await r.ReadAsync(ct)) result.Add(r.GetString(0));
        return result;
    }

    private static string DecryptSubscription(string encoded)
    {
        var raw = Convert.FromBase64String(encoded); if (raw.Length < 28) throw new CryptographicException("Invalid encrypted subscription.");
        var keyText = Environment.GetEnvironmentVariable("TIYA_PUSH_STORAGE_KEY") ?? throw new CryptographicException("Push storage key missing.");
        var key = Convert.FromHexString(keyText); if (key.Length != 32) throw new CryptographicException("Push storage key must be 32 bytes.");
        var plain = new byte[raw.Length - 28];
        using var aes = new AesGcm(key, 16); aes.Decrypt(raw.AsSpan(0,12), raw.AsSpan(28), raw.AsSpan(12,16), plain);
        return Encoding.UTF8.GetString(plain);
    }

    private async Task RevokeSubscription(string endpoint, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE manager_push_subscriptions SET revoked_at=$n WHERE endpoint_hash=$h AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$h", hash); await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task Complete(long id, string state, string? error, CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE manager_push_outbox SET state=$s,sent_at=CASE WHEN $s='sent' THEN $n ELSE NULL END,last_error=$e WHERE id=$id AND state='processing'";
        cmd.Parameters.AddWithValue("$s", state); cmd.Parameters.AddWithValue("$n", DateTimeOffset.UtcNow.ToString("O")); cmd.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value); cmd.Parameters.AddWithValue("$id", id); await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task Retry(long id, int attempts, bool dead, DateTimeOffset next, string error, CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString); await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE manager_push_outbox SET state=$s,attempts=$a,next_attempt_at=$n,last_error=$e WHERE id=$id";
        cmd.Parameters.AddWithValue("$s", dead ? "dead" : "pending"); cmd.Parameters.AddWithValue("$a", attempts); cmd.Parameters.AddWithValue("$n", next.ToString("O")); cmd.Parameters.AddWithValue("$e", error); cmd.Parameters.AddWithValue("$id", id); await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record OutboxItem(long Id, string ManagerId, string Payload, int Attempts);
}
