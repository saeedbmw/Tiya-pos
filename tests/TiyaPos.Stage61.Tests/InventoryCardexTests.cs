using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InventoryCardexTests
{
    [Fact]
    public void Cardex_lists_opening_and_adjustment_movements_with_authenticated_actor()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var variantId = service.AddProduct(
                "کالای کاردکس", "آزمایشی", "CARDEX-OPEN-001", "۴۰", "آبی",
                250000, 120000, 5, 2);
            service.AdjustStock(variantId, 3, "ورود اصلاحی", "cardex-adjust-001");

            var rows = service.GetStockCardex(variantId);

            Assert.Equal(2, rows.Count);
            Assert.Equal("adjustment", rows[0].MovementType);
            Assert.Equal(3, rows[0].QuantityDelta);
            Assert.Equal("qa-cardex-manager", rows[0].CreatedBy);
            Assert.Equal("manual", rows[0].ReferenceType);
            Assert.Equal("opening", rows[1].MovementType);
            Assert.Equal(5, rows[1].QuantityDelta);
            Assert.Equal("qa-cardex-manager", rows[1].CreatedBy);
            Assert.All(rows, row => Assert.Equal(variantId, row.VariantId));
        });
    }

    [Fact]
    public void Cardex_date_filters_are_inclusive_and_reversed_ranges_are_rejected()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var variantId = service.AddProduct(
                "کالای فیلتر کاردکس", null, "CARDEX-DATE-001", null, null,
                1000, 500, 4, 1);
            service.AdjustStock(variantId, 2, "اصلاح تاریخ‌دار", "cardex-date-adjust");

            Execute(database, """
                UPDATE stock_movements
                SET created_at=CASE movement_type
                    WHEN 'opening' THEN '2026-12-30 10:00:00'
                    ELSE '2026-12-31 11:00:00'
                END
                WHERE variant_id=(SELECT id FROM variants WHERE barcode='CARDEX-DATE-001')
                """);

            var rows = service.GetStockCardex(variantId, new DateOnly(2026, 12, 31), new DateOnly(2026, 12, 31));

            var row = Assert.Single(rows);
            Assert.Equal("adjustment", row.MovementType);
            Assert.Throws<InvalidOperationException>(() =>
                service.GetStockCardex(variantId, new DateOnly(2027, 1, 1), new DateOnly(2026, 12, 31)));
        });
    }

    [Fact]
    public void Cardex_rejects_non_positive_variant_identity()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<ArgumentOutOfRangeException>(() => service.GetStockCardex(0));
        });
    }

    [Fact]
    public void Seller_cannot_read_manager_only_cardex()
    {
        WithDatabase((database, manager, seller) =>
        {
            var variantId = new InventoryService(database, manager).AddProduct(
                "کالای دسترسی کاردکس", null, "CARDEX-AUTH-001", null, null,
                1000, 500, 2, 0);

            Assert.Throws<UnauthorizedAccessException>(() =>
                new InventoryService(database, seller).GetStockCardex(variantId));
        });
    }

    private static void WithDatabase(Action<PosDatabase, UserSession, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-cardex-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            Execute(database, """
                INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                VALUES('qa-cardex-manager','QA Cardex Manager','qa-only','manager',1);
                INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                VALUES('qa-cardex-seller','QA Cardex Seller','qa-only','seller',1);
                """);
            action(database, LoadSession(database, "qa-cardex-manager"), LoadSession(database, "qa-cardex-seller"));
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

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
