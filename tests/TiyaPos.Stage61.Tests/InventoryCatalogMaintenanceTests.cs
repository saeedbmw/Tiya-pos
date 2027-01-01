using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InventoryCatalogMaintenanceTests
{
    [Fact]
    public void Product_and_variant_edits_are_manager_only_audited_and_never_change_stock()
    {
        WithDatabase((database, manager, seller) =>
        {
            var service = new InventoryService(database, manager);
            var first = service.AddProduct("بلوز قدیمی", "لباس", "CAT-MAINT-001", "۴ سال", "آبی", 250000, 120000, 7, 2);
            var row = Assert.Single(service.Search("CAT-MAINT-001"));
            service.UpdateProductDetails(row.ProductId, "بلوز جدید", "پوشاک");
            service.UpdateVariantDetails(first, "CAT-MAINT-001-A", "۵ سال", "سرمه‌ای", 290000, 140000, 3);

            var updated = Assert.Single(service.Search("CAT-MAINT-001-A"));
            Assert.Equal("بلوز جدید", updated.ProductName);
            Assert.Equal("۵ سال", updated.Size);
            Assert.Equal("سرمه‌ای", updated.Color);
            Assert.Equal(290000L, updated.SalePrice);
            Assert.Equal((long?)140000L, updated.PurchasePrice);
            Assert.Equal(7, updated.Stock);
            Assert.Equal(3, updated.MinimumStock);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.updated'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='variant.updated'"));

            Assert.Throws<UnauthorizedAccessException>(() =>
                new InventoryService(database, seller).UpdateVariantDetails(first, "SELLER-EDIT", null, null, 1, 1, 0));
            Assert.Equal(7L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={first}"));
        });
    }

    [Fact]
    public void Duplicate_barcode_is_rejected_without_changing_variant_or_audit()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var first = service.AddProduct("کالای یک", null, "CAT-UNIQUE-001", null, null, 1000, 500, 2, 0);
            var second = service.AddProduct("کالای دو", null, "CAT-UNIQUE-002", null, null, 1000, 500, 3, 0);

            var error = Assert.Throws<InvalidOperationException>(() =>
                service.UpdateVariantDetails(second, "CAT-UNIQUE-001", "سایز", "رنگ", 1200, 600, 1));

            Assert.Contains("بارکد", error.Message);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM variants WHERE id={second} AND barcode='CAT-UNIQUE-002'"));
            Assert.Equal(3L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={second}"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='variant.updated'"));
            Assert.Equal(2L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={first}"));
        });
    }

    [Fact]
    public void Deactivated_variants_are_hidden_by_default_retained_and_can_be_reactivated()
    {
        WithDatabase((database, manager, _) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("تنوع قابل غیرفعال‌سازی", null, "CAT-ACTIVE-001", null, null, 1000, 500, 5, 1);

            service.SetVariantActive(id, false, "توقف عرضه");
            Assert.Empty(service.Search("CAT-ACTIVE-001"));
            var inactive = Assert.Single(service.Search("CAT-ACTIVE-001", includeInactive: true));
            Assert.False(inactive.IsActive);
            Assert.Equal(5, inactive.Stock);

            service.SetVariantActive(id, true, "بازگشت به فروش");
            var active = Assert.Single(service.Search("CAT-ACTIVE-001"));
            Assert.True(active.IsActive);
            Assert.Equal(5, active.Stock);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='variant.deactivated'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='variant.activated'"));
        });
    }

    [Fact]
    public void Invalid_catalog_updates_and_seller_status_changes_are_rejected()
    {
        WithDatabase((database, manager, seller) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("تنوع اعتبارسنجی", null, "CAT-VALIDATE-001", null, null, 1000, 500, 4, 1);
            Assert.Throws<InvalidOperationException>(() => service.UpdateProductDetails(0, "نام", null));
            Assert.Throws<InvalidOperationException>(() => service.UpdateProductDetails(1, " ", null));
            Assert.Throws<InvalidOperationException>(() => service.UpdateVariantDetails(id, " ", null, null, 1000, 500, 1));
            Assert.Throws<InvalidOperationException>(() => service.UpdateVariantDetails(id, "CAT-VALIDATE-001", null, null, -1, 500, 1));
            Assert.Throws<UnauthorizedAccessException>(() => new InventoryService(database, seller).SetVariantActive(id, false));
            Assert.True(Assert.Single(service.Search("CAT-VALIDATE-001")).IsActive);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action IN ('product.updated','variant.updated','variant.deactivated')"));
        });
    }

    private static void WithDatabase(Action<PosDatabase, UserSession, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-catalog-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                    VALUES('qa-catalog-manager','QA Catalog Manager','qa-only','manager',1);
                    INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                    VALUES('qa-catalog-seller','QA Catalog Seller','qa-only','seller',1);
                    """;
                cmd.ExecuteNonQuery();
            }
            action(database, LoadSession(database, "qa-catalog-manager"), LoadSession(database, "qa-catalog-seller"));
        }
        finally
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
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
}
