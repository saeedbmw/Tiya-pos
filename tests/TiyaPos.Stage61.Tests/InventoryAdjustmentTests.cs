using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InventoryAdjustmentTests
{
    [Fact]
    public void Structured_adjustment_uses_positive_quantity_and_records_direction_category_and_actor_once()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var variantId = service.AddProduct(
                "کالای اصلاح ساختاریافته", null, "ADJUST-STRUCT-001", "۴۲", "مشکی",
                300000, 150000, 10, 3);

            service.AdjustStock(variantId, 3, StockAdjustmentDirection.Increase, "سایر",
                "ورود پیدا شده در شمارش مجدد", "adjust-structured-increase-001");
            service.AdjustStock(variantId, 3, StockAdjustmentDirection.Increase, "سایر",
                "ورود پیدا شده در شمارش مجدد", "adjust-structured-increase-001");
            service.AdjustStock(variantId, 2, StockAdjustmentDirection.Decrease, "کسری انبار",
                "کسری شمارش قفسه", "adjust-structured-decrease-001");

            Assert.Equal(11L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variantId}"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE quantity_delta=3 AND reason='سایر: ورود پیدا شده در شمارش مجدد'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE quantity_delta=-2 AND reason='کسری انبار: کسری شمارش قفسه'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE reason_category='سایر'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE reason_category='کسری انبار'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted' AND details_json LIKE '%reasonCategory%'"));
            Assert.All(service.GetStockCardex(variantId).Where(x => x.MovementType == "adjustment"),
                row => Assert.Equal("qa-adjust-manager", row.CreatedBy));
        });
    }

    [Fact]
    public void Structured_adjustment_rejects_invalid_quantity_direction_and_reason_without_side_effects()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var variantId = service.AddProduct(
                "کالای اعتبارسنجی اصلاح", null, "ADJUST-VALIDATE-001", null, null,
                1000, 500, 4, 1);
            var before = Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variantId}");

            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 0,
                StockAdjustmentDirection.Increase, "مفقودی", null, "adjust-invalid-zero"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, -2,
                StockAdjustmentDirection.Decrease, "مفقودی", null, "adjust-invalid-negative"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 1,
                (StockAdjustmentDirection)99, "مفقودی", null, "adjust-invalid-direction"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 1,
                StockAdjustmentDirection.Increase, "علت نامعتبر", null, "adjust-invalid-category"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 1,
                StockAdjustmentDirection.Increase, "سایر", "  ", "adjust-other-without-note"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 1,
                StockAdjustmentDirection.Increase, "مفقودی", new string('x', 501), "adjust-note-too-long"));
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(variantId, 5,
                StockAdjustmentDirection.Decrease, "کسری انبار", null, "adjust-below-zero"));

            Assert.Equal(before, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variantId}"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void Existing_stock_adjustments_table_is_migrated_with_reason_category_column()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-adjustment-migration-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE stock_adjustments (
                        operation_key TEXT PRIMARY KEY,
                        variant_id INTEGER NOT NULL,
                        quantity_delta INTEGER NOT NULL,
                        reason TEXT NOT NULL,
                        created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        created_by TEXT NOT NULL DEFAULT 'local-operator'
                    )
                    """;
                cmd.ExecuteNonQuery();
            }

            database.Initialize();

            using var verify = database.OpenConnection();
            using var columns = verify.CreateCommand();
            columns.CommandText = "PRAGMA table_info(stock_adjustments)";
            using var reader = columns.ExecuteReader();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) names.Add(reader.GetString(1));
            Assert.Contains("reason_category", names);
        }
        finally
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var pool = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(pool);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    [Fact]
    public void Seller_cannot_use_structured_stock_adjustment()
    {
        WithDatabase((database, manager, seller) =>
        {
            var variantId = new InventoryService(database, manager).AddProduct(
                "کالای دسترسی اصلاح", null, "ADJUST-AUTH-001", null, null,
                1000, 500, 2, 0);
            var service = new InventoryService(database, seller);

            Assert.Throws<UnauthorizedAccessException>(() => service.AdjustStock(variantId, 1,
                StockAdjustmentDirection.Increase, "اصلاح ثبت قبلی", null, "adjust-seller-denied"));
            Assert.Equal(2L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variantId}"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments"));
        });
    }

    private static void WithDatabase(Action<PosDatabase, UserSession, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-adjustment-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            Execute(database, """
                INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                VALUES('qa-adjust-manager','QA Adjustment Manager','qa-only','manager',1);
                INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                VALUES('qa-adjust-seller','QA Adjustment Seller','qa-only','seller',1);
                """);
            action(database, LoadSession(database, "qa-adjust-manager"), LoadSession(database, "qa-adjust-seller"));
        }
        finally
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var pool = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(pool);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    private static UserSession LoadSession(PosDatabase database, string username)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,username,display_name,role FROM app_users WHERE username=$username";
        cmd.Parameters.AddWithValue("$username", username);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        return new UserSession(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
