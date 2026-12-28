using System.IO;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record RecoveredInvoiceRow(
    string InvoiceNumber, long TotalToman, string Tag, string SourceType, string SourceId,
    string ActorUsername, string ActorRole, string Reason, DateTime RecoveredAt);

/// <summary>Read-only searchable history of invoices committed from recovered carts.</summary>
public sealed class RecoveryAuditService(PosDatabase database)
{
    public IReadOnlyList<RecoveredInvoiceRow> Search(UserSession actor, string? searchText = null, int limit = 500)
    {
        if (actor is null || !actor.IsManager) throw new UnauthorizedAccessException("سوابق فاکتورهای بازیابی‌شده فقط برای مدیر مجاز است.");
        var query = (searchText ?? "").Trim();
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.invoice_number,s.total_toman,a.tag,a.source_type,a.source_id,
                   a.actor_username,a.actor_role,a.reason,a.recovered_at
            FROM sale_recovery_audit a
            JOIN sales s ON s.id=a.sale_id
            WHERE $q='' OR s.invoice_number LIKE $like OR a.actor_username LIKE $like
              OR a.actor_role LIKE $like OR a.reason LIKE $like
              OR a.source_id LIKE $like OR a.tag LIKE $like
            ORDER BY a.recovered_at DESC,a.sale_id DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$like", $"%{query}%");
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        using var reader = cmd.ExecuteReader();
        var rows = new List<RecoveredInvoiceRow>();
        while (reader.Read())
        {
            var stored = reader.GetString(8);
            if (!DateTime.TryParse(stored, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var recoveredAt))
                throw new InvalidDataException("زمان ثبت بازیابی نامعتبر است؛ سوابق را حذف یا اصلاح نکنید.");
            rows.Add(new RecoveredInvoiceRow(reader.GetString(0), reader.GetInt64(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7), recoveredAt));
        }
        return rows;
    }
}
