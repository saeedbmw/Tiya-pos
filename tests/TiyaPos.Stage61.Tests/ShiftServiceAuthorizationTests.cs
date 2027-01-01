using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class ShiftServiceAuthorizationTests
{
    [Fact]
    public void OpenShift_rejects_forged_session_identity_without_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var forged = seller with { Username = "other-user" };
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.OpenShift(forged, 1000));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='shift';"));
        });
    }

    [Fact]
    public void OpenShift_rejects_revoked_user_session_without_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.OpenShift(seller, 1000));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='shift';"));
        });
    }

    [Fact]
    public void AddCashMovement_rejects_revoked_session_without_cash_or_audit_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var shiftId = SeedOpenShift(database, seller);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddCashMovement(seller, shiftId, "cash_in", 500, "تست"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement';"));
        });
    }

    [Fact]
    public void CloseShift_rejects_revoked_session_without_closing_shift_or_auditing()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-seller", "seller");
            var shiftId = SeedOpenShift(database, seller);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-seller';");
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.CloseShift(seller, shiftId, 0));

            Assert.Equal("open", ScalarText(database, "SELECT status FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.closed';"));
        });
    }

    [Fact]
    public void ListRecentShifts_rejects_forged_and_revoked_manager_sessions()
    {
        WithDatabase(database =>
        {
            var manager = SeedUser(database, "shift-manager", "manager");
            var service = new ShiftService(database);
            var forged = manager with { Username = "different-manager" };
            Assert.Throws<UnauthorizedAccessException>(() => service.ListRecentShifts(forged));

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='shift-manager';");
            Assert.Throws<UnauthorizedAccessException>(() => service.ListRecentShifts(manager));
        });
    }

    [Fact]
    public void GetSnapshot_denies_seller_access_to_another_users_shift_but_allows_manager()
    {
        WithDatabase(database =>
        {
            var firstSeller = SeedUser(database, "shift-seller-one", "seller");
            var secondSeller = SeedUser(database, "shift-seller-two", "seller");
            var manager = SeedUser(database, "shift-manager", "manager");
            var shiftId = SeedOpenShift(database, secondSeller);
            var service = new ShiftService(database);

            Assert.Throws<UnauthorizedAccessException>(() => service.GetSnapshot(shiftId, firstSeller));
            Assert.NotNull(service.GetSnapshot(shiftId, secondSeller));
            Assert.NotNull(service.GetSnapshot(shiftId, manager));
        });
    }


    [Fact]
    public void OpenShift_rejects_negative_cash_and_duplicate_open_shift_without_extra_writes()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-open-seller", "seller");
            var service = new ShiftService(database);

            Assert.Throws<ArgumentOutOfRangeException>(() => service.OpenShift(seller, -1));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='shift';"));

            var shiftId = service.OpenShift(seller, 12500, "شروع صندوق");
            Assert.Equal(shiftId, service.GetOpenShiftId(seller));
            Assert.Throws<InvalidOperationException>(() => service.OpenShift(seller, 5000, "شیفت تکراری"));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions WHERE status='open';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.opened';"));
            Assert.Equal(12500L, Scalar(database, "SELECT opening_cash_toman FROM shift_sessions WHERE id=" + shiftId + ";"));
        });
    }

    [Fact]
    public void OpenShift_rejects_a_second_store_shift_for_a_different_user_without_writes()
    {
        WithDatabase(database =>
        {
            var firstSeller = SeedUser(database, "shift-first-seller", "seller");
            var secondSeller = SeedUser(database, "shift-second-seller", "seller");
            var service = new ShiftService(database);
            var firstShiftId = service.OpenShift(firstSeller, 25000, "شیفت فروشگاه");

            var error = Assert.Throws<InvalidOperationException>(() =>
                service.OpenShift(secondSeller, 10000, "شیفت هم‌زمان"));

            Assert.Contains("یک شیفت باز", error.Message);
            Assert.Equal(firstShiftId, service.GetOpenShiftId(firstSeller));
            Assert.Null(service.GetOpenShiftId(secondSeller));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM shift_sessions WHERE status='open';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.opened';"));
        });
    }

    [Fact]
    public void Cash_movements_update_shift_snapshot_and_write_one_audit_per_movement()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-cash-seller", "seller");
            var service = new ShiftService(database);
            var shiftId = service.OpenShift(seller, 50000);

            service.AddCashMovement(seller, shiftId, "cash_in", 7000, "تأمین پول خرد");
            service.AddCashMovement(seller, shiftId, "cash_out", 2500, "هزینه ارسال");

            var snapshot = Assert.IsType<ShiftSnapshot>(service.GetSnapshot(shiftId, seller));
            Assert.Equal(50000L, snapshot.OpeningCash);
            Assert.Equal(7000L, snapshot.CashIn);
            Assert.Equal(2500L, snapshot.CashOut);
            Assert.Equal(54500L, snapshot.ExpectedCash);
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements WHERE shift_id=" + shiftId + ";"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement' AND entity_id='" + shiftId + "';"));
            Assert.Equal("shift-cash-seller", ScalarText(database, "SELECT created_by FROM shift_cash_movements WHERE shift_id=" + shiftId + " ORDER BY id LIMIT 1;"));
            Assert.Equal("تأمین پول خرد", ScalarText(database, "SELECT reason FROM shift_cash_movements WHERE shift_id=" + shiftId + " AND movement_type='cash_in';"));
        });
    }

    [Fact]
    public void Cash_out_cannot_exceed_available_cash_and_rejected_attempt_writes_nothing()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-cash-limit-seller", "seller");
            var service = new ShiftService(database);
            var shiftId = service.OpenShift(seller, 50000);

            Assert.Throws<InvalidOperationException>(() =>
                service.AddCashMovement(seller, shiftId, "cash_out", 50001, "برداشت بیش از موجودی"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements WHERE shift_id=" + shiftId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement' AND entity_id='" + shiftId + "';"));

            service.AddCashMovement(seller, shiftId, "cash_out", 50000, "برداشت تمام موجودی");
            Assert.Throws<InvalidOperationException>(() =>
                service.AddCashMovement(seller, shiftId, "cash_out", 1, "برداشت پس از اتمام موجودی"));

            var snapshot = Assert.IsType<ShiftSnapshot>(service.GetSnapshot(shiftId, seller));
            Assert.Equal(0L, snapshot.ExpectedCash);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements WHERE shift_id=" + shiftId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement' AND entity_id='" + shiftId + "';"));
        });
    }

    [Fact]
    public void CloseShift_calculates_expected_cash_from_active_cash_sales_and_cash_movements_only()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-close-seller", "seller");
            var service = new ShiftService(database);
            var shiftId = service.OpenShift(seller, 50000);

            SeedSale(database, shiftId, "shift-active-sale", "SHIFT-ACTIVE", false,
                ("نقدی", 12000), ("کارتخوان", 70000), ("نسیه", 3000));
            SeedSale(database, shiftId, "shift-cancelled-sale", "SHIFT-CANCELLED", true,
                ("نقدی", 9000));
            service.AddCashMovement(seller, shiftId, "cash_in", 4000, "پول خرد");
            service.AddCashMovement(seller, shiftId, "cash_out", 2500, "هزینه ارسال");

            var result = service.CloseShift(seller, shiftId, 63000, "پایان روز");

            Assert.Equal(63500L, result.ExpectedCash);
            Assert.Equal(63000L, result.ActualCash);
            Assert.Equal(-500L, result.Difference);
            Assert.Equal(12000L, result.CashSales);
            Assert.Equal(70000L, result.CardSales);
            Assert.Equal(3000L, result.CreditSales);
            Assert.Equal("closed", ScalarText(database, "SELECT status FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(63500L, Scalar(database, "SELECT expected_cash_toman FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(-500L, Scalar(database, "SELECT cash_difference_toman FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.closed' AND entity_id='" + shiftId + "';"));
        });
    }

    [Fact]
    public void CloseShift_audit_failure_rolls_back_shift_status_and_close_totals()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-audit-seller", "seller");
            var service = new ShiftService(database);
            var shiftId = service.OpenShift(seller, 20000);
            Execute(database, """
                CREATE TRIGGER reject_stage61_shift_close_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='shift.closed'
                BEGIN
                    SELECT RAISE(ABORT, 'shift close audit unavailable');
                END;
                """);

            Assert.Throws<SqliteException>(() => service.CloseShift(seller, shiftId, 20000));

            Assert.Equal("open", ScalarText(database, "SELECT status FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT CASE WHEN closed_at IS NULL OR closed_at='' THEN 1 ELSE 0 END FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT CASE WHEN expected_cash_toman IS NULL THEN 1 ELSE 0 END FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.closed';"));
        });
    }

    [Fact]
    public void Closed_shift_rejects_further_cash_movements_and_duplicate_close_without_new_records()
    {
        WithDatabase(database =>
        {
            var seller = SeedUser(database, "shift-final-seller", "seller");
            var service = new ShiftService(database);
            var shiftId = service.OpenShift(seller, 10000);
            service.CloseShift(seller, shiftId, 10000);

            Assert.Throws<InvalidOperationException>(() =>
                service.AddCashMovement(seller, shiftId, "cash_in", 1000, "بعد از بستن"));
            Assert.Throws<InvalidOperationException>(() => service.CloseShift(seller, shiftId, 10000));

            Assert.Equal("closed", ScalarText(database, "SELECT status FROM shift_sessions WHERE id=" + shiftId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM shift_cash_movements WHERE shift_id=" + shiftId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.closed' AND entity_id='" + shiftId + "';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='shift.cash_movement';"));
        });
    }

    private static long SeedSale(
        PosDatabase database, long shiftId, string operationKey, string invoiceNumber, bool cancelled,
        params (string Method, long Amount)[] payments)
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var sale = db.CreateCommand();
        sale.Transaction = tx;
        sale.CommandText = """
            INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,
                payment_method,received_toman,created_by,shift_id,cancelled_at)
            VALUES($key,$invoice,0,0,0,'test',0,'shift-test',$shift,$cancelled);
            SELECT last_insert_rowid();
            """;
        sale.Parameters.AddWithValue("$key", operationKey);
        sale.Parameters.AddWithValue("$invoice", invoiceNumber);
        sale.Parameters.AddWithValue("$shift", shiftId);
        sale.Parameters.AddWithValue("$cancelled", cancelled ? "2026-12-29 10:00:00" : DBNull.Value);
        var saleId = Convert.ToInt64(sale.ExecuteScalar());

        foreach (var payment in payments)
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO sale_payments(sale_id,method,amount_toman) VALUES($sale,$method,$amount)";
            insert.Parameters.AddWithValue("$sale", saleId);
            insert.Parameters.AddWithValue("$method", payment.Method);
            insert.Parameters.AddWithValue("$amount", payment.Amount);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return saleId;
    }

    private static UserSession SeedUser(PosDatabase database, string username, string role)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES($u,$d,'test-only',$r,1); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$d", username);
        cmd.Parameters.AddWithValue("$r", role);
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        return new UserSession(id, username, username, role);
    }

    private static long SeedOpenShift(PosDatabase database, UserSession user)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,status) VALUES($id,$name,0,'open'); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$id", user.UserId);
        cmd.Parameters.AddWithValue("$name", user.Username);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string? ScalarText(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar());
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-shift-auth-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            action(database);
        }
        finally
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var poolConnection = new SqliteConnection(connectionString))
                SqliteConnection.ClearPool(poolConnection);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
