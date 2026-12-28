using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InventoryServiceAuthorizationTests
{
    [Fact]
    public void Seller_cannot_read_inventory_supplier_or_supplier_balance_data_but_manager_can()
    {
        WithDatabase((database, seller, manager) =>
        {
            var sellerService = new InventoryService(database, seller);
            Assert.Throws<UnauthorizedAccessException>(() => sellerService.Search());
            Assert.Throws<UnauthorizedAccessException>(() => sellerService.Suppliers());
            Assert.Throws<UnauthorizedAccessException>(() => sellerService.SupplierBalance(1));

            var managerService = new InventoryService(database, manager);
            Assert.NotEmpty(managerService.Search());
            Assert.NotNull(managerService.Suppliers());
            Assert.Equal(0, managerService.SupplierBalance(1));
        });
    }

    [Fact]
    public void Seller_cannot_create_products_or_suppliers()
    {
        WithDatabase((database, seller, _) =>
        {
            var service = new InventoryService(database, seller);
            Assert.Throws<UnauthorizedAccessException>(() => service.AddSupplier("فروشنده آزمایشی", null, null));
            Assert.Throws<UnauthorizedAccessException>(() => service.AddProduct("کالای آزمایشی", null, "AUTH-SELLER-001", null, null, 1000, 500, 0, 0));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM suppliers WHERE name='فروشنده آزمایشی'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM products WHERE name='کالای آزمایشی'"));
        });
    }

    [Fact]
    public void Seller_cannot_register_purchase_or_supplier_payment()
    {
        WithDatabase((database, seller, _) =>
        {
            var service = new InventoryService(database, seller);
            Assert.Throws<UnauthorizedAccessException>(() => service.ReceivePurchase(null, null,
                [new PurchaseLineInput(1, 1, 1000)], null, "auth-purchase-seller"));
            Assert.Throws<UnauthorizedAccessException>(() => service.RecordSupplierPayment(1, 1000, "نقدی", null, null, null, null));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='auth-purchase-seller'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
        });
    }

    [Fact]
    public void Seller_cannot_adjust_stock_or_complete_stocktake()
    {
        WithDatabase((database, seller, _) =>
        {
            var service = new InventoryService(database, seller);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<UnauthorizedAccessException>(() => service.AdjustStock(1, 1, "تست دسترسی"));
            Assert.Throws<UnauthorizedAccessException>(() => service.RecordStocktake(1, checked((int)before + 1), "تست دسترسی", "auth-stocktake-seller"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='auth-stocktake-seller'"));
        });
    }

    [Fact]
    public void Seller_forged_and_revoked_manager_sessions_cannot_change_defective_inventory()
    {
        WithDatabase((database, seller, manager) =>
        {
            var sellerService = new InventoryService(database, seller);
            Assert.Throws<UnauthorizedAccessException>(() => sellerService.MoveToDefective(1, 1, "تست"));
            Assert.Throws<UnauthorizedAccessException>(() => sellerService.DisposeDefective(1, 1, "تست"));

            var forged = seller with { Role = "manager" };
            Assert.Throws<UnauthorizedAccessException>(() => new InventoryService(database, forged).Search());
            Assert.Throws<UnauthorizedAccessException>(() => new InventoryService(database, forged).MoveToDefective(1, 1, "تست"));

            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager'");
            var staleManager = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => staleManager.Search());
            Assert.Throws<UnauthorizedAccessException>(() => staleManager.AdjustStock(1, 1, "تست"));

            Execute(database, "UPDATE app_users SET role='manager',is_active=0 WHERE username='qa-manager'");
            Assert.Throws<UnauthorizedAccessException>(() => new InventoryService(database, manager).Suppliers());
        });
    }

    private static void WithDatabase(Action<PosDatabase, UserSession, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-inventory-auth-{Guid.NewGuid():N}.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var database = new PosDatabase();
            database.Initialize();
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-stage61','QA Seller','qa-only','seller',1)");
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-manager','QA Manager','qa-only','manager',1)");
            action(database, LoadSession(database, "qa-stage61"), LoadSession(database, "qa-manager"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            var cs = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
            using (var pool = new SqliteConnection(cs)) SqliteConnection.ClearPool(pool);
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
        cmd.CommandText = "SELECT id,username,display_name,role FROM app_users WHERE username=$u";
        cmd.Parameters.AddWithValue("$u", username);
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