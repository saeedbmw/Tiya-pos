using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record CustomerRecord(long Id, string Mobile, string FullName, string? Note, long BalanceToman, long DepositToman);
public sealed record CustomerLedgerEntry(long Id, string EntryType, long AmountToman, string? Note, DateTime CreatedAt, string? InvoiceNumber);

public sealed class CustomerService(PosDatabase database)
{
    public IReadOnlyList<CustomerRecord> Search(string query = "")
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.id,c.mobile,c.full_name,c.note,
              COALESCE((SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger l WHERE l.customer_id=c.id),0),
              c.deposit_balance_toman
            FROM customers c WHERE c.is_active=1 AND ($q='' OR c.mobile LIKE $like OR c.full_name LIKE $like)
            ORDER BY c.full_name LIMIT 200
            """;
        cmd.Parameters.AddWithValue("$q", query.Trim()); cmd.Parameters.AddWithValue("$like", $"%{query.Trim()}%");
        using var r = cmd.ExecuteReader(); var result = new List<CustomerRecord>();
        while (r.Read()) result.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), r.GetInt64(5)));
        return result;
    }

    public long Save(string mobile, string fullName, string? note = null)
    {
        mobile = NormalizeMobile(mobile);
        if (mobile.Length < 10 || mobile.Length > 13 || mobile.Any(c => !char.IsDigit(c) && c != '+')) throw new InvalidOperationException("شماره موبایل معتبر نیست.");
        if (string.IsNullOrWhiteSpace(fullName)) throw new InvalidOperationException("نام مشتری را وارد کنید.");
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO customers(mobile,full_name,note) VALUES($m,$n,$note) ON CONFLICT(mobile) DO UPDATE SET full_name=excluded.full_name,note=excluded.note RETURNING id";
        cmd.Parameters.AddWithValue("$m", mobile); cmd.Parameters.AddWithValue("$n", fullName.Trim()); cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    public void AddDeposit(long customerId, long amountToman, string? note)
    {
        if (amountToman <= 0) throw new InvalidOperationException("مبلغ بیعانه باید بیشتر از صفر باشد.");
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        using (var update = db.CreateCommand()) { update.Transaction = tx; update.CommandText = "UPDATE customers SET deposit_balance_toman=deposit_balance_toman+$a WHERE id=$id AND is_active=1"; update.Parameters.AddWithValue("$a", amountToman); update.Parameters.AddWithValue("$id", customerId); if (update.ExecuteNonQuery()!=1) throw new InvalidOperationException("مشتری پیدا نشد."); }
        InsertLedger(db, tx, customerId, null, "deposit", amountToman, note ?? "دریافت بیعانه");
        tx.Commit();
    }

    public void ReceiveDebtPayment(long customerId, long amountToman, string method, string? note = null)
    {
        if (amountToman <= 0) throw new InvalidOperationException("مبلغ پرداخت باید بیشتر از صفر باشد.");
        if (method is not ("نقدی" or "کارتخوان" or "کارت‌به‌کارت")) throw new InvalidOperationException("روش دریافت معتبر نیست.");
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        var balance = GetDebtBalance(db, tx, customerId);
        if (amountToman > balance) throw new InvalidOperationException("مبلغ پرداخت از بدهی باقی‌مانده بیشتر است.");
        InsertLedger(db, tx, customerId, null, "payment", amountToman, $"دریافت بدهی - {method}" + (string.IsNullOrWhiteSpace(note) ? "" : $" - {note.Trim()}"));
        InsertAudit(db, tx, "customer.debt_payment", customerId, new { amountToman, method, note });
        tx.Commit();
    }

    public void ApplyDepositToDebt(long customerId, long amountToman)
    {
        if (amountToman <= 0) throw new InvalidOperationException("مبلغ مصرف بیعانه باید بیشتر از صفر باشد.");
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        var balance = GetDebtBalance(db, tx, customerId);
        using (var update = db.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE customers SET deposit_balance_toman=deposit_balance_toman-$a WHERE id=$id AND is_active=1 AND deposit_balance_toman >= $a";
            update.Parameters.AddWithValue("$a", amountToman); update.Parameters.AddWithValue("$id", customerId);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("موجودی بیعانه کافی نیست یا مشتری پیدا نشد.");
        }
        if (amountToman > balance) throw new InvalidOperationException("مبلغ بیعانه مصرفی از بدهی باقی‌مانده بیشتر است.");
        InsertLedger(db, tx, customerId, null, "deposit_used", amountToman, "استفاده از بیعانه برای تسویه بدهی");
        InsertLedger(db, tx, customerId, null, "payment", amountToman, "تسویه بدهی از محل بیعانه");
        InsertAudit(db, tx, "customer.deposit_applied", customerId, new { amountToman });
        tx.Commit();
    }

    public IReadOnlyList<CustomerLedgerEntry> GetStatement(long customerId, int limit = 500)
    {
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT l.id,l.entry_type,l.amount_toman,l.note,l.created_at,s.invoice_number
            FROM customer_ledger l LEFT JOIN sales s ON s.id=l.sale_id
            WHERE l.customer_id=$id ORDER BY l.id DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$id", customerId); cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        using var r = cmd.ExecuteReader(); var rows = new List<CustomerLedgerEntry>();
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3), DateTime.TryParse(r.GetString(4), out var dt) ? dt : DateTime.MinValue, r.IsDBNull(5) ? null : r.GetString(5)));
        return rows;
    }

    private static long GetDebtBalance(SqliteConnection db, SqliteTransaction tx, long customerId)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END),0) FROM customer_ledger WHERE customer_id=$id";
        cmd.Parameters.AddWithValue("$id", customerId);
        using var check = db.CreateCommand(); check.Transaction = tx; check.CommandText = "SELECT COUNT(*) FROM customers WHERE id=$id AND is_active=1"; check.Parameters.AddWithValue("$id", customerId);
        if ((long)check.ExecuteScalar()! != 1) throw new InvalidOperationException("مشتری پیدا نشد.");
        return (long)cmd.ExecuteScalar()!;
    }

    private static void InsertLedger(SqliteConnection db, SqliteTransaction tx, long customerId, long? saleId, string type, long amount, string? note)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note) VALUES($customer,$sale,$type,$amount,$note)";
        cmd.Parameters.AddWithValue("$customer", customerId); cmd.Parameters.AddWithValue("$sale", (object?)saleId ?? DBNull.Value); cmd.Parameters.AddWithValue("$type", type); cmd.Parameters.AddWithValue("$amount", amount); cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value); cmd.ExecuteNonQuery();
    }

    private static void InsertAudit(SqliteConnection db, SqliteTransaction tx, string action, long customerId, object details)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES('local-operator',$action,'customer',$id,$details)";
        cmd.Parameters.AddWithValue("$action", action); cmd.Parameters.AddWithValue("$id", customerId.ToString()); cmd.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(details)); cmd.ExecuteNonQuery();
    }

    public static string NormalizeMobile(string mobile) => new string(mobile.Trim().Where(c => char.IsDigit(c) || c == '+').ToArray());
}
