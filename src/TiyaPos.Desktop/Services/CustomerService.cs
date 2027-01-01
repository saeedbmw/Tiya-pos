using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record CustomerRecord(long Id, string Mobile, string FullName, string? Note, long BalanceToman, long DepositToman);
public sealed record CustomerLedgerEntry(long Id, string EntryType, long AmountToman, string? Note, DateTime CreatedAt, string? InvoiceNumber);

public sealed class CustomerService(PosDatabase database)
{
    public CustomerRecord? GetById(long customerId)
    {
        if (customerId <= 0) return null;
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.id,c.mobile,c.full_name,c.note,
              COALESCE((SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger l WHERE l.customer_id=c.id),0),
              c.deposit_balance_toman
            FROM customers c WHERE c.id=$id AND c.is_active=1
            """;
        cmd.Parameters.AddWithValue("$id", customerId);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new CustomerRecord(r.GetInt64(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), r.GetInt64(5))
            : null;
    }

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
        if (mobile.Length < 10 || mobile.Length > 13 ||
            (mobile.StartsWith('+') ? mobile.Skip(1).Any(c => c is < '0' or > '9') : mobile.Any(c => c is < '0' or > '9')))
            throw new InvalidOperationException("شماره موبایل معتبر نیست.");
        if (string.IsNullOrWhiteSpace(fullName)) throw new InvalidOperationException("نام مشتری را وارد کنید.");
        using var db = database.OpenConnection(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO customers(mobile,full_name,note) VALUES($m,$n,$note) ON CONFLICT(mobile) DO UPDATE SET full_name=excluded.full_name,note=excluded.note RETURNING id";
        cmd.Parameters.AddWithValue("$m", mobile); cmd.Parameters.AddWithValue("$n", fullName.Trim()); cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    public void AddDeposit(long customerId, long amountToman, string? note, string operationKey, UserSession actor)
        => ExecuteFinancial(customerId, amountToman, "deposit", "نقدی", note, operationKey, actor);

    public void ReceiveDebtPayment(long customerId, long amountToman, string method, string? note, string operationKey, UserSession actor)
        => ExecuteFinancial(customerId, amountToman, "payment", method, note, operationKey, actor);

    public void ApplyDepositToDebt(long customerId, long amountToman, string operationKey, UserSession actor)
        => ExecuteFinancial(customerId, amountToman, "deposit_apply", "بیعانه", null, operationKey, actor);

    private void ExecuteFinancial(long customerId, long amountToman, string type, string method, string? note, string operationKey, UserSession actor)
    {
        if (actor is null || !actor.IsManager) throw new UnauthorizedAccessException("عملیات مالی مشتری فقط برای مدیر مجاز است.");
        if (customerId <= 0 || amountToman <= 0) throw new InvalidOperationException("مشتری یا مبلغ معتبر نیست.");
        if (string.IsNullOrWhiteSpace(operationKey) || operationKey.Trim().Length > 128) throw new InvalidOperationException("شناسه عملیات معتبر نیست.");
        if (type == "payment" && method is not ("نقدی" or "کارتخوان" or "کارت‌به‌کارت")) throw new InvalidOperationException("روش دریافت معتبر نیست.");
        operationKey = operationKey.Trim(); note = (note ?? "").Trim();
        if (note.Length > 500) throw new InvalidOperationException("توضیح بیش از حد طولانی است.");
        using var db = database.OpenConnection(); using var tx = db.BeginTransaction();
        using (var managerCheck = db.CreateCommand())
        {
            managerCheck.Transaction = tx;
            managerCheck.CommandText = "SELECT COUNT(*) FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
            managerCheck.Parameters.AddWithValue("$id", actor.UserId);
            managerCheck.Parameters.AddWithValue("$username", actor.Username);
            if (actor.UserId <= 0 || (long)managerCheck.ExecuteScalar()! != 1)
                throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
        }
        using (var prior = db.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText = "SELECT customer_id,operation_type,amount_toman,method,note,actor FROM customer_operations WHERE operation_key=$key";
            prior.Parameters.AddWithValue("$key", operationKey);
            using var r = prior.ExecuteReader();
            if (r.Read())
            {
                if (r.GetInt64(0)!=customerId || r.GetString(1)!=type || r.GetInt64(2)!=amountToman || r.GetString(3)!=method || r.GetString(4)!=note || r.GetString(5)!=actor.Username)
                    throw new InvalidOperationException("شناسه عملیات با اطلاعات متفاوت قبلاً استفاده شده است.");
                tx.Commit(); return;
            }
        }
        var balance = GetDebtBalance(db, tx, customerId);
        if (type != "deposit" && amountToman > balance) throw new InvalidOperationException("مبلغ از مانده بدهی بیشتر است.");
        if (type != "payment")
        {
            using var update = db.CreateCommand(); update.Transaction = tx;
            update.CommandText = type == "deposit"
                ? "UPDATE customers SET deposit_balance_toman=deposit_balance_toman+$a WHERE id=$id AND is_active=1 AND deposit_balance_toman <= 9223372036854775807-$a"
                : "UPDATE customers SET deposit_balance_toman=deposit_balance_toman-$a WHERE id=$id AND is_active=1 AND deposit_balance_toman >= $a";
            update.Parameters.AddWithValue("$a", amountToman); update.Parameters.AddWithValue("$id", customerId);
            if (update.ExecuteNonQuery()!=1) throw new InvalidOperationException("بیعانه کافی نیست یا ظرفیت مانده تکمیل شده است.");
        }
        using (var op = db.CreateCommand())
        {
            op.Transaction=tx; op.CommandText="INSERT INTO customer_operations(operation_key,customer_id,operation_type,amount_toman,method,note,actor) VALUES($key,$id,$type,$amount,$method,$note,$actor)";
            op.Parameters.AddWithValue("$key",operationKey); op.Parameters.AddWithValue("$id",customerId); op.Parameters.AddWithValue("$type",type); op.Parameters.AddWithValue("$amount",amountToman); op.Parameters.AddWithValue("$method",method); op.Parameters.AddWithValue("$note",note); op.Parameters.AddWithValue("$actor",actor.Username); op.ExecuteNonQuery();
        }
        var description = $"{method} | {note} | عملیات {operationKey}";
        if (type == "deposit_apply") InsertLedger(db,tx,customerId,null,"deposit_used",amountToman,description);
        InsertLedger(db,tx,customerId,null,type=="deposit_apply" ? "payment" : type,amountToman,description);
        InsertAudit(db,tx,"customer."+type,customerId,new { amountToman,method,note,operationKey },actor.Username);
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
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3), DateTime.TryParse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : DateTime.MinValue, r.IsDBNull(5) ? null : r.GetString(5)));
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

    private static void InsertAudit(SqliteConnection db, SqliteTransaction tx, string action, long customerId, object details, string actor)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,$action,'customer',$id,$details)";
        cmd.Parameters.AddWithValue("$actor", actor); cmd.Parameters.AddWithValue("$action", action); cmd.Parameters.AddWithValue("$id", customerId.ToString()); cmd.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(details)); cmd.ExecuteNonQuery();
    }

    public static string NormalizeMobile(string mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile)) return string.Empty;
        var normalized = new System.Text.StringBuilder(mobile.Length);
        foreach (var source in mobile.Trim())
        {
            var digit = source switch
            {
                >= '\u06F0' and <= '\u06F9' => (char)('0' + source - '\u06F0'),
                >= '\u0660' and <= '\u0669' => (char)('0' + source - '\u0660'),
                _ => source
            };
            if (digit is >= '0' and <= '9')
            {
                normalized.Append(digit);
                continue;
            }
            if (digit == '+' && normalized.Length == 0)
            {
                normalized.Append(digit);
                continue;
            }
            if (char.IsWhiteSpace(digit) || digit is '-' or '(' or ')')
                continue;

            // Do not silently strip letters or unexpected punctuation into a valid number.
            return string.Empty;
        }
        return normalized.ToString();
    }
}
