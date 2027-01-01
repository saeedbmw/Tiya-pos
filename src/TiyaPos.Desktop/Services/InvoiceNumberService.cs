using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

/// <summary>Allocates durable, sequential six-digit invoice numbers for active carts.</summary>
public sealed class InvoiceNumberService(PosDatabase database)
{
    public string Reserve(string operationKey)
    {
        ValidateOperationKey(operationKey);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        var invoice = Reserve(db, tx, operationKey);
        tx.Commit();
        return invoice;
    }

    public void Release(string operationKey)
    {
        if (string.IsNullOrWhiteSpace(operationKey)) return;
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var find = db.CreateCommand();
        find.Transaction = tx;
        find.CommandText = "SELECT invoice_number FROM invoice_number_reservations WHERE operation_key=$key";
        find.Parameters.AddWithValue("$key", operationKey);
        var value = find.ExecuteScalar() as string;
        if (value is not null)
        {
            using var delete = db.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM invoice_number_reservations WHERE operation_key=$key";
            delete.Parameters.AddWithValue("$key", operationKey);
            delete.ExecuteNonQuery();
            // Reclaim only the most recently allocated unused number; never create a hole
            // before a later outstanding reservation.
            if (int.TryParse(value, out var number))
            {
                using var reclaim = db.CreateCommand();
                reclaim.Transaction = tx;
                reclaim.CommandText = "UPDATE invoice_number_sequence SET next_number=$number WHERE id=1 AND next_number=$after AND NOT EXISTS(SELECT 1 FROM sales WHERE invoice_number=$invoice) AND NOT EXISTS(SELECT 1 FROM invoice_number_reservations WHERE invoice_number=$invoice)";
                reclaim.Parameters.AddWithValue("$number", number);
                reclaim.Parameters.AddWithValue("$after", number + 1);
                reclaim.Parameters.AddWithValue("$invoice", value);
                reclaim.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    internal static string Reserve(SqliteConnection db, SqliteTransaction tx, string operationKey)
    {
        ValidateOperationKey(operationKey);
        using (var existing = db.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT invoice_number FROM invoice_number_reservations WHERE operation_key=$key";
            existing.Parameters.AddWithValue("$key", operationKey);
            if (existing.ExecuteScalar() is string reserved) return reserved;
        }

        using var read = db.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT next_number FROM invoice_number_sequence WHERE id=1";
        var next = Convert.ToInt32(read.ExecuteScalar() ?? throw new InvalidOperationException("شمارنده شماره فاکتور مقداردهی نشده است."));
        if (next is < 1 or > 999999)
            throw new InvalidOperationException("ظرفیت شماره‌گذاری شش‌رقمی فاکتورها تکمیل شده است.");
        var invoice = next.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

        using (var advance = db.CreateCommand())
        {
            advance.Transaction = tx;
            advance.CommandText = "UPDATE invoice_number_sequence SET next_number=$next WHERE id=1 AND next_number=$current";
            advance.Parameters.AddWithValue("$next", next + 1);
            advance.Parameters.AddWithValue("$current", next);
            if (advance.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("تخصیص شماره فاکتور هم‌زمان تغییر کرد؛ ثبت را دوباره انجام دهید.");
        }
        using (var insert = db.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO invoice_number_reservations(operation_key,invoice_number) VALUES($key,$invoice)";
            insert.Parameters.AddWithValue("$key", operationKey);
            insert.Parameters.AddWithValue("$invoice", invoice);
            insert.ExecuteNonQuery();
        }
        return invoice;
    }

    private static void ValidateOperationKey(string operationKey)
    {
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Length > 128)
            throw new ArgumentException("شناسه عملیات برای تخصیص شماره فاکتور معتبر نیست.", nameof(operationKey));
    }
}
