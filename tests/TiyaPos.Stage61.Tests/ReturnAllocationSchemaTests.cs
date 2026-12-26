using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class ReturnAllocationSchemaTests
{
    [Fact]
    public void Initialize_creates_return_allocation_table_with_debt_invariant()
    {
        WithDatabase(database =>
        {
            using var db = database.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='return_customer_allocations'";
            var sql = command.ExecuteScalar() as string;

            Assert.NotNull(sql);
            Assert.Contains("debt_applied_toman <= debt_before_toman", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("excess_method", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("actor_user_id", sql, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Initialize_migrates_return_allocation_to_unrestricted_stable_payment_method_fields()
    {
        WithDatabase(database =>
        {
            using var db = database.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA table_info(return_customer_allocations)";
            using var reader = command.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) columns.Add(reader.GetString(1));

            Assert.Contains("excess_method_id", columns);
            Assert.Contains("excess_method_title", columns);
            Assert.Contains("settlement_status", columns);
            Assert.Contains("reference", columns);

            using var schema = db.CreateCommand();
            schema.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='return_customer_allocations'";
            var sql = schema.ExecuteScalar() as string;
            Assert.NotNull(sql);
            Assert.DoesNotContain("excess_method IN", sql, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Cash_refund_is_subtracted_from_shift_expected_cash()
    {
        WithDatabase(database =>
        {
            long userId;
            using (var db = database.OpenConnection())
            {
                using (var user = db.CreateCommand())
                {
                    user.CommandText = """
                        INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                        VALUES('seller-test','فروشنده آزمون','test-hash','seller',1);
                        SELECT last_insert_rowid();
                        """;
                    userId = Convert.ToInt64(user.ExecuteScalar());
                }

                using var shift = db.CreateCommand();
                shift.CommandText = """
                    INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,note)
                    VALUES($user,'seller-test',100000,'test');
                    SELECT last_insert_rowid();
                    """;
                shift.Parameters.AddWithValue("$user", userId);
                var shiftId = Convert.ToInt64(shift.ExecuteScalar());

                using var cashOut = db.CreateCommand();
                cashOut.CommandText = """
                    INSERT INTO shift_cash_movements(shift_id,movement_type,amount_toman,reason,created_by)
                    VALUES($shift,'cash_out',15000,'بازپرداخت مرجوعی آزمون','seller-test')
                    """;
                cashOut.Parameters.AddWithValue("$shift", shiftId);
                cashOut.ExecuteNonQuery();

                var snapshot = new ShiftService(database).GetSnapshot(shiftId);
                Assert.NotNull(snapshot);
                Assert.Equal(85000, snapshot.ExpectedCash);
                Assert.Equal(15000, snapshot.CashOut);
            }
        });
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-{Guid.NewGuid():N}.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var database = new PosDatabase();
            database.Initialize();
            action(database);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);

            // Microsoft.Data.Sqlite pools connections by connection string.
            // Clear only this temporary database's pool before deleting its files.
            var poolConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var poolConnection = new SqliteConnection(poolConnectionString))
            {
                SqliteConnection.ClearPool(poolConnection);
            }

            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}