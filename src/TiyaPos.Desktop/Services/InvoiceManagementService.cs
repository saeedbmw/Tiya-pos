using Microsoft.Data.Sqlite;
using System.Globalization;

namespace TiyaPos.Services;

public sealed record InvoiceListItem(
    long SaleId, string InvoiceNumber, string CreatedAt, string? CustomerName,
    string? CustomerMobile, long TotalToman, string PaymentSummary, int ItemCount,
    string CreatedBy, bool IsCancelled, string? CancelledAt, string? CancelledBy,
    string? CancellationReason)
{
    public string InvoiceNumberDisplay => PersianInvoiceFormat.Digits(InvoiceNumber);
    public string CreatedAtDisplay => PersianInvoiceFormat.Date(CreatedAt);
    public string TotalTomanDisplay => PersianInvoiceFormat.Number(TotalToman);
    public string ItemCountDisplay => PersianInvoiceFormat.Number(ItemCount);
    public string? CancelledAtDisplay => CancelledAt is null ? null : PersianInvoiceFormat.Date(CancelledAt);
    public string StatusText => IsCancelled ? "لغوشده" : "فعال";
}

/// <summary>Read-only invoice history queries. Mutations remain delegated to SalesService.</summary>
public sealed class InvoiceManagementService(PosDatabase database)
{
    public IReadOnlyList<InvoiceListItem> Search(string? searchText = null, string status = "all",
        DateTime? fromDate = null, DateTime? toDate = null)
    {
        if (status is not ("all" or "active" or "cancelled"))
            throw new ArgumentOutOfRangeException(nameof(status));
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.id,s.invoice_number,s.created_at,c.full_name,c.mobile,s.total_toman,
                   COALESCE((SELECT group_concat(p.method || ': ' || printf('%,d',p.amount_toman),' | ')
                             FROM sale_payments p WHERE p.sale_id=s.id),s.payment_method),
                   COUNT(DISTINCT sl.id),s.created_by,s.cancelled_at,s.cancelled_by,s.cancellation_reason
            FROM sales s
            LEFT JOIN customers c ON c.id=s.customer_id
            LEFT JOIN sale_lines sl ON sl.sale_id=s.id
            WHERE ($status='all' OR ($status='active' AND s.cancelled_at IS NULL) OR ($status='cancelled' AND s.cancelled_at IS NOT NULL))
              AND ($search='' OR s.invoice_number LIKE $searchLike OR COALESCE(c.full_name,'') LIKE $searchLike
                   OR COALESCE(c.mobile,'') LIKE $searchLike OR s.created_by LIKE $searchLike)
              AND ($fromDate IS NULL OR substr(s.created_at,1,10) >= $fromDate)
              AND ($toDate IS NULL OR substr(s.created_at,1,10) < $toDate)
            GROUP BY s.id
            ORDER BY s.created_at DESC,s.id DESC
            LIMIT 2000;
            """;
        var search = PersianInvoiceFormat.NormalizeSearch(searchText?.Trim() ?? string.Empty);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$search", search);
        cmd.Parameters.AddWithValue("$searchLike", $"%{search}%");
        cmd.Parameters.AddWithValue("$fromDate", fromDate is null ? DBNull.Value : fromDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toDate", toDate is null ? DBNull.Value : toDate.Value.Date.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var results = new List<InvoiceListItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(new InvoiceListItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5), reader.GetString(6), reader.GetInt32(7), reader.GetString(8),
                !reader.IsDBNull(9), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11)));
        return results;
    }
}




internal static class PersianInvoiceFormat
{
    private static readonly PersianCalendar Calendar = new();
    public static string Digits(string value) => PersianNumberConverter.ToPersianDigits(value);
    public static string Number(long value) => Digits(value.ToString("N0", CultureInfo.InvariantCulture));
    public static string Date(string value)
    {
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            return Digits(value);
        var formatted = $"{Calendar.GetYear(date):0000}/{Calendar.GetMonth(date):00}/{Calendar.GetDayOfMonth(date):00} {date:HH:mm}";
        return Digits(formatted);
    }
    public static string NormalizeSearch(string value) => string.Concat(value.Select(ch =>
        ch is >= '\u06F0' and <= '\u06F9' ? (char)('0' + ch - '\u06F0') :
        ch is >= '\u0660' and <= '\u0669' ? (char)('0' + ch - '\u0660') : ch));
}