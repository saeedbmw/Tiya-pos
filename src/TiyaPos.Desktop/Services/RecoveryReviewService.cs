using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

/// <summary>
/// Appends a manager's non-destructive review note to the audit log.
/// This service never clears or changes a recovery snapshot and never finalizes a sale.
/// </summary>
public sealed class RecoveryReviewService(PosDatabase database)
{
    public void RecordReviewNote(UserSession actor, RecoverySnapshot expectedSnapshot, string note)
    {
        if (actor is null || !actor.IsManager || string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("ثبت یادداشت تطبیق فقط برای مدیر معتبر مجاز است.");
        if (expectedSnapshot is null || string.IsNullOrWhiteSpace(expectedSnapshot.CacheKey))
            throw new ArgumentException("شناسه و نسخه انتخاب‌شده عملیات بازیابی الزامی است.", nameof(expectedSnapshot));
        var cacheKey = expectedSnapshot.CacheKey;

        var normalizedNote = note?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedNote) || normalizedNote.Length < 10 || normalizedNote.Length > 1000)
            throw new ArgumentException("یادداشت باید بین ۱۰ تا ۱۰۰۰ نویسه باشد.", nameof(note));

        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var read = db.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT operation_type,payload_json,updated_at FROM recovery_cache WHERE cache_key=$key";
        read.Parameters.AddWithValue("$key", cacheKey);
        using var reader = read.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("این عملیات دیگر در فهرست بازیابی وجود ندارد؛ فهرست را به‌روزرسانی کنید.");
        var operationType = reader.GetString(0);
        var payloadJson = reader.GetString(1);
        var updatedAt = reader.GetString(2);
        reader.Close();

        // Recovery review notes are scoped to unfinished sales carts only.
        // Reject other recovery payload types before writing any audit record.
        var expectedUpdatedAt = expectedSnapshot.UpdatedAtStorage ?? expectedSnapshot.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        if (!string.Equals(operationType, expectedSnapshot.OperationType, StringComparison.Ordinal)
            || !string.Equals(payloadJson, expectedSnapshot.PayloadJson, StringComparison.Ordinal)
            || !string.Equals(updatedAt, expectedUpdatedAt, StringComparison.Ordinal))
            throw new InvalidOperationException("این عملیات پس از بازشدن فهرست تغییر کرده است؛ فهرست را به‌روزرسانی و دوباره انتخاب کنید.");

        if (!string.Equals(operationType, "sales-cart", StringComparison.Ordinal))
            throw new InvalidOperationException("یادداشت تطبیق فقط برای عملیات بازیابی سبد فروش مجاز است.");

        var details = JsonSerializer.Serialize(new
        {
            cacheKey,
            operationType,
            snapshotUpdatedAt = updatedAt,
            note = normalizedNote,
            effect = "note_only_snapshot_unchanged"
        });

        using var audit = db.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = """
            INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json)
            VALUES($actor,'recovery_review_note','recovery_snapshot',$entity,$details)
            """;
        audit.Parameters.AddWithValue("$actor", actor.Username);
        audit.Parameters.AddWithValue("$entity", cacheKey);
        audit.Parameters.AddWithValue("$details", details);
        audit.ExecuteNonQuery();

        // Re-read within the same transaction to assert this note was attached to a still-present snapshot.
        using var verify = db.CreateCommand();
        verify.Transaction = tx;
        verify.CommandText = "SELECT COUNT(*) FROM recovery_cache WHERE cache_key=$key AND operation_type=$type AND payload_json=$payload AND updated_at=$updated";
        verify.Parameters.AddWithValue("$key", cacheKey);
        verify.Parameters.AddWithValue("$type", operationType);
        verify.Parameters.AddWithValue("$payload", payloadJson);
        verify.Parameters.AddWithValue("$updated", updatedAt);
        if (Convert.ToInt64(verify.ExecuteScalar()) != 1)
            throw new InvalidOperationException("اطلاعات عملیات هنگام ثبت یادداشت تغییر کرده است؛ دوباره تلاش کنید.");

        tx.Commit();
    }
}
