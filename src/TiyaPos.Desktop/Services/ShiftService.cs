using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TiyaPos.Services;

public sealed record ShiftSnapshot(long Id, long OpeningCash, long CashSales, long CardSales, long CreditSales,
    long CashIn, long CashOut, long ExpectedCash, DateTime OpenedAt);
public sealed record ShiftCloseResult(long ExpectedCash, long ActualCash, long Difference, long CashSales, long CardSales, long CreditSales);

public sealed class ShiftService(PosDatabase database)
{
    public long? GetOpenShiftId(UserSession actor)
    {
        using var db = database.OpenConnection();
        RequireActiveUser(db, null, actor);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM shift_sessions WHERE user_id=$u AND status='open' ORDER BY id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$u", actor.UserId);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    public long OpenShift(UserSession actor, long openingCashToman, string? note = null)
    {
        if (openingCashToman < 0) throw new ArgumentOutOfRangeException(nameof(openingCashToman), "موجودی اولیه نمی‌تواند منفی باشد.");
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireActiveUser(db, tx, actor);
        using (var existing = db.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT COUNT(*) FROM shift_sessions WHERE user_id=$u AND status='open'";
            existing.Parameters.AddWithValue("$u", actor.UserId);
            if (Convert.ToInt32(existing.ExecuteScalar()) > 0) throw new InvalidOperationException("برای این کاربر شیفت باز وجود دارد.");
        }
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,note) VALUES($u,$a,$c,$n); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$u", actor.UserId);
        cmd.Parameters.AddWithValue("$a", actorName);
        cmd.Parameters.AddWithValue("$c", openingCashToman);
        cmd.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value);
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        Audit(db, tx, actorName, "shift.opened", id, new { openingCashToman, note });
        tx.Commit();
        return id;
    }

    public ShiftSnapshot? GetSnapshot(long shiftId, UserSession actor)
    {
        using var db = database.OpenConnection();
        RequireActiveUser(db, null, actor);
        using (var owner = db.CreateCommand())
        {
            owner.CommandText = "SELECT user_id FROM shift_sessions WHERE id=$id";
            owner.Parameters.AddWithValue("$id", shiftId);
            var value = owner.ExecuteScalar();
            if (value is null or DBNull) return null;
            var ownerId = Convert.ToInt64(value);
            if (!actor.IsManager && ownerId != actor.UserId)
                throw new UnauthorizedAccessException("فروشنده فقط مجاز به مشاهده اطلاعات شیفت خودش است.");
        }
        return GetSnapshotCore(shiftId);
    }

    public void AddCashMovement(UserSession actor, long shiftId, string type, long amount, string reason)
    {
        if (shiftId <= 0) throw new ArgumentOutOfRangeException(nameof(shiftId));
        if (type is not ("cash_in" or "cash_out")) throw new ArgumentException("نوع گردش وجه نامعتبر است.");
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
            throw new ArgumentException("شرح گردش وجه الزامی است و نباید بیشتر از ۵۰۰ نویسه باشد.");
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireActiveUser(db, tx, actor);

        long expectedCash;
        using (var state = db.CreateCommand())
        {
            state.Transaction = tx;
            state.CommandText = """
                SELECT s.opening_cash_toman,
                  COALESCE((
                    SELECT SUM(p.amount_toman)
                    FROM sales x
                    JOIN sale_payments p ON p.sale_id=x.id
                    LEFT JOIN payment_methods pm ON pm.method_id=p.method_id
                    WHERE x.shift_id=s.id AND x.cancelled_at IS NULL
                      AND COALESCE(pm.method_group, CASE p.method
                        WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                        WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='cash'
                  ),0),
                  COALESCE((
                    SELECT SUM(CASE WHEN movement_type='cash_in' THEN amount_toman ELSE -amount_toman END)
                    FROM shift_cash_movements WHERE shift_id=s.id
                  ),0)
                FROM shift_sessions s
                WHERE s.id=$id AND s.user_id=$u AND s.status='open'
                """;
            state.Parameters.AddWithValue("$id", shiftId);
            state.Parameters.AddWithValue("$u", actor.UserId);
            using var reader = state.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("شیفت باز معتبر برای این کاربر پیدا نشد.");
            try { expectedCash = checked(checked(reader.GetInt64(0) + reader.GetInt64(1)) + reader.GetInt64(2)); }
            catch (OverflowException)
            {
                throw new InvalidOperationException("موجودی قابل محاسبه صندوق از محدوده مجاز خارج شده است؛ گردش وجه ثبت نشد.");
            }
        }

        if (type == "cash_out")
        {
            if (expectedCash < 0 || amount > expectedCash)
                throw new InvalidOperationException("مبلغ خروجی از وجه نقد موجود در صندوق بیشتر است؛ فقط موجودی نقدی قابل برداشت است.");
        }
        else
        {
            try { _ = checked(expectedCash + amount); }
            catch (OverflowException)
            {
                throw new InvalidOperationException("موجودی صندوق پس از این ورود از محدوده مجاز خارج می‌شود.");
            }
        }

        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO shift_cash_movements(shift_id,movement_type,amount_toman,reason,created_by) VALUES($s,$t,$a,$r,$u)";
            cmd.Parameters.AddWithValue("$s", shiftId);
            cmd.Parameters.AddWithValue("$t", type);
            cmd.Parameters.AddWithValue("$a", amount);
            cmd.Parameters.AddWithValue("$r", reason.Trim());
            cmd.Parameters.AddWithValue("$u", actorName);
            cmd.ExecuteNonQuery();
        }
        Audit(db, tx, actorName, "shift.cash_movement", shiftId, new { type, amount, reason = reason.Trim() });
        tx.Commit();
    }

    public ShiftCloseResult CloseShift(UserSession actor, long shiftId, long actualCashToman, string? note = null)
    {
        if (actualCashToman < 0) throw new ArgumentOutOfRangeException(nameof(actualCashToman));
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireActiveUser(db, tx, actor);
        using var read = db.CreateCommand();
        read.Transaction = tx;
        read.CommandText = """
            SELECT s.opening_cash_toman,
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='cash' THEN p.amount_toman ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='card' THEN p.amount_toman ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='store_credit' THEN p.amount_toman ELSE 0 END),0)
            FROM shift_sessions s
            LEFT JOIN sales x ON x.shift_id=s.id AND x.cancelled_at IS NULL
            LEFT JOIN sale_payments p ON p.sale_id=x.id
            LEFT JOIN payment_methods pm ON pm.method_id=p.method_id
            WHERE s.id=$id AND s.user_id=$u AND s.status='open'
            GROUP BY s.id
            """;
        read.Parameters.AddWithValue("$id", shiftId);
        read.Parameters.AddWithValue("$u", actor.UserId);
        using var r = read.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("شیفت باز برای بستن پیدا نشد.");
        var opening = r.GetInt64(0);
        var cash = r.GetInt64(1);
        var card = r.GetInt64(2);
        var credit = r.GetInt64(3);
        r.Close();
        long net;
        using (var movement = db.CreateCommand())
        {
            movement.Transaction = tx;
            movement.CommandText = "SELECT COALESCE(SUM(CASE WHEN movement_type='cash_in' THEN amount_toman ELSE -amount_toman END),0) FROM shift_cash_movements WHERE shift_id=$id";
            movement.Parameters.AddWithValue("$id", shiftId);
            net = Convert.ToInt64(movement.ExecuteScalar());
        }
        var expected = checked(opening + cash + net);
        var difference = checked(actualCashToman - expected);
        using (var close = db.CreateCommand())
        {
            close.Transaction = tx;
            close.CommandText = "UPDATE shift_sessions SET status='closed',closed_by=$a,closed_at=CURRENT_TIMESTAMP,actual_cash_toman=$actual,expected_cash_toman=$expected,cash_difference_toman=$diff,note=CASE WHEN $note IS NULL THEN note ELSE COALESCE(note || ' | ','') || $note END WHERE id=$id AND status='open'";
            close.Parameters.AddWithValue("$a", actorName);
            close.Parameters.AddWithValue("$actual", actualCashToman);
            close.Parameters.AddWithValue("$expected", expected);
            close.Parameters.AddWithValue("$diff", difference);
            close.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            close.Parameters.AddWithValue("$id", shiftId);
            if (close.ExecuteNonQuery() != 1) throw new InvalidOperationException("شیفت هم‌زمان بسته شده است.");
        }
        Audit(db, tx, actorName, "shift.closed", shiftId, new { opening, cash, card, credit, expected, actualCashToman, difference, note });
        tx.Commit();
        return new ShiftCloseResult(expected, actualCashToman, difference, cash, card, credit);
    }

    public IReadOnlyList<(string User, string OpenedAt, long Expected, string Status)> ListRecentShifts(UserSession actor)
    {
        using var db = database.OpenConnection();
        RequireActiveUser(db, null, actor, requireManager: true);
        var rows = new List<(string, string, long, string)>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT u.display_name,s.opened_at,s.id,s.status FROM shift_sessions s JOIN app_users u ON u.id=s.user_id ORDER BY s.id DESC LIMIT 100";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetInt64(2);
            var status = r.GetString(3);
            var snapshot = status == "open" ? GetSnapshotCore(id) : null;
            rows.Add((r.GetString(0), r.GetString(1), snapshot?.ExpectedCash ?? 0, status));
        }
        return rows;
    }

    private ShiftSnapshot? GetSnapshotCore(long shiftId)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.id,s.opening_cash_toman,s.opened_at,
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='cash' THEN p.amount_toman ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='card' THEN p.amount_toman ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN COALESCE(pm.method_group, CASE p.method
                WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card'
                WHEN 'نسیه' THEN 'store_credit' ELSE 'other' END)='store_credit' THEN p.amount_toman ELSE 0 END),0)
            FROM shift_sessions s
            LEFT JOIN sales x ON x.shift_id=s.id AND x.cancelled_at IS NULL
            LEFT JOIN sale_payments p ON p.sale_id=x.id
            LEFT JOIN payment_methods pm ON pm.method_id=p.method_id
            WHERE s.id=$id GROUP BY s.id
            """;
        cmd.Parameters.AddWithValue("$id", shiftId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var opening = r.GetInt64(1);
        var opened = DateTime.TryParse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : DateTime.Now;
        var cash = r.GetInt64(3);
        var card = r.GetInt64(4);
        var credit = r.GetInt64(5);
        r.Close();
        using var moves = db.CreateCommand();
        moves.CommandText = "SELECT COALESCE(SUM(CASE WHEN movement_type='cash_in' THEN amount_toman ELSE -amount_toman END),0),COALESCE(SUM(CASE WHEN movement_type='cash_in' THEN amount_toman ELSE 0 END),0),COALESCE(SUM(CASE WHEN movement_type='cash_out' THEN amount_toman ELSE 0 END),0) FROM shift_cash_movements WHERE shift_id=$id";
        moves.Parameters.AddWithValue("$id", shiftId);
        using var mr = moves.ExecuteReader();
        mr.Read();
        var net = mr.GetInt64(0);
        var cashIn = mr.GetInt64(1);
        var cashOut = mr.GetInt64(2);
        return new ShiftSnapshot(shiftId, opening, cash, card, credit, cashIn, cashOut, checked(checked(opening + cash) + net), opened);
    }

    private static string RequireActiveUser(SqliteConnection db, SqliteTransaction? tx, UserSession actor, bool requireManager = false)
    {
        if (actor is null || actor.UserId <= 0 || string.IsNullOrWhiteSpace(actor.Username))
            throw new UnauthorizedAccessException("نشست کاربر معتبر نیست.");
        if (requireManager && !actor.IsManager)
            throw new UnauthorizedAccessException("فقط مدیر فعال مجاز به مشاهده گزارش شیفت‌ها است.");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT username FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role=$role AND is_active=1";
        cmd.Parameters.AddWithValue("$id", actor.UserId);
        cmd.Parameters.AddWithValue("$username", actor.Username);
        cmd.Parameters.AddWithValue("$role", actor.Role);
        var persistedUsername = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(persistedUsername))
            throw new UnauthorizedAccessException("نشست کاربر معتبر یا فعال نیست.");
        return persistedUsername;
    }

    private static void Audit(SqliteConnection db, SqliteTransaction tx, string actor, string action, long id, object details)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,$x,'shift',$id,$d)";
        cmd.Parameters.AddWithValue("$a", actor);
        cmd.Parameters.AddWithValue("$x", action);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(details));
        cmd.ExecuteNonQuery();
    }
}
