using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record RecoverySnapshot(string CacheKey, string OperationType, string PayloadJson, DateTime UpdatedAt, string? UpdatedAtStorage = null);

/// <summary>Durable snapshots of unfinished UI operations. Critical edits are persisted immediately; the five-minute interval is an additional checkpoint, not a database backup.</summary>
public sealed class RecoveryCacheService(PosDatabase database)
{
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMinutes(5);

    public void Save<T>(string cacheKey, string operationType, T payload)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || string.IsNullOrWhiteSpace(operationType))
            throw new ArgumentException("شناسه و نوع عملیات بازیابی الزامی است.");
        var json = JsonSerializer.Serialize(payload);
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO recovery_cache(cache_key,operation_type,payload_json,updated_at)
            VALUES($k,$t,$p,strftime('%Y-%m-%d %H:%M:%f','now'))
            ON CONFLICT(cache_key) DO UPDATE SET
                operation_type=excluded.operation_type,
                payload_json=excluded.payload_json,
                updated_at=CASE
                    WHEN strftime('%Y-%m-%d %H:%M:%f','now') > recovery_cache.updated_at
                        THEN strftime('%Y-%m-%d %H:%M:%f','now')
                    ELSE strftime('%Y-%m-%d %H:%M:%f',julianday(recovery_cache.updated_at)+1.0/86400000.0)
                END
            """;
        cmd.Parameters.AddWithValue("$k", cacheKey); cmd.Parameters.AddWithValue("$t", operationType); cmd.Parameters.AddWithValue("$p", json);
        cmd.ExecuteNonQuery();
    }

    // Reserve an empty slot atomically; never overwrite an unresolved financial operation.
    public bool TryReserve<T>(string cacheKey, string operationType, T payload)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || string.IsNullOrWhiteSpace(operationType))
            throw new ArgumentException("شناسه و نوع عملیات بازیابی الزامی است.");
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO recovery_cache(cache_key,operation_type,payload_json,updated_at) VALUES($k,$t,$p,strftime('%Y-%m-%d %H:%M:%f','now')) ON CONFLICT(cache_key) DO NOTHING";
        cmd.Parameters.AddWithValue("$k", cacheKey); cmd.Parameters.AddWithValue("$t", operationType); cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(payload));
        return cmd.ExecuteNonQuery() == 1;
    }

    public RecoverySnapshot? Get(string cacheKey)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT cache_key,operation_type,payload_json,updated_at FROM recovery_cache WHERE cache_key=$k";
        cmd.Parameters.AddWithValue("$k", cacheKey); using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var updatedAtStorage = r.GetString(3);
        var updated = ParseUpdatedAt(updatedAtStorage);
        return new RecoverySnapshot(r.GetString(0), r.GetString(1), r.GetString(2), updated, updatedAtStorage);
    }

    public T? Deserialize<T>(RecoverySnapshot snapshot) => JsonSerializer.Deserialize<T>(snapshot.PayloadJson);

    public IReadOnlyList<RecoverySnapshot> ListPending()
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT cache_key,operation_type,payload_json,updated_at FROM recovery_cache ORDER BY updated_at DESC";
        using var r = cmd.ExecuteReader(); var items = new List<RecoverySnapshot>();
        while (r.Read()) { var updatedAtStorage = r.GetString(3); var updated = ParseUpdatedAt(updatedAtStorage); items.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),updated,updatedAtStorage)); }
        return items;
    }

    // SQLite CURRENT_TIMESTAMP is stored in a canonical UTC-like text format without an offset.
    // Parse it invariantly and fail closed; silently substituting DateTime.MinValue could make
    // a corrupted recovery record appear to have a legitimate review timestamp.
    private static DateTime ParseUpdatedAt(string value)
    {
        if (!DateTime.TryParseExact(value, new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss" },
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var updated))
            throw new System.IO.InvalidDataException("زمان ذخیره عملیات بازیابی خراب یا نامعتبر است؛ این رکورد را بدون بررسی مدیر پاک نکنید.");
        return updated;
    }

    // Compare the complete selected snapshot, including its timestamp, before deleting.
    // A stale UI instance must never erase a later save that happens to reuse the same payload.
    public bool ClearIfMatches(RecoverySnapshot expectedSnapshot)
    {
        if (expectedSnapshot is null || string.IsNullOrWhiteSpace(expectedSnapshot.CacheKey)
            || string.IsNullOrWhiteSpace(expectedSnapshot.OperationType))
            throw new ArgumentException("نسخه معتبر عملیات بازیابی برای پاک‌سازی الزامی است.", nameof(expectedSnapshot));

        var expectedUpdatedAt = expectedSnapshot.UpdatedAtStorage ?? expectedSnapshot.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM recovery_cache WHERE cache_key=$k AND operation_type=$t AND payload_json=$p AND updated_at=$updated";
        cmd.Parameters.AddWithValue("$k", expectedSnapshot.CacheKey);
        cmd.Parameters.AddWithValue("$t", expectedSnapshot.OperationType);
        cmd.Parameters.AddWithValue("$p", expectedSnapshot.PayloadJson);
        cmd.Parameters.AddWithValue("$updated", expectedUpdatedAt);
        return cmd.ExecuteNonQuery() == 1;
    }

    public void Clear(string cacheKey)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM recovery_cache WHERE cache_key=$k"; cmd.Parameters.AddWithValue("$k", cacheKey); cmd.ExecuteNonQuery();
    }

    public void ClearAll()
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand(); cmd.CommandText = "DELETE FROM recovery_cache"; cmd.ExecuteNonQuery();
    }
}
