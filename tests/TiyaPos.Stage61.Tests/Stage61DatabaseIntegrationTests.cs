using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class Stage61DatabaseIntegrationTests
{
    [Fact]
    public void Database_initialization_is_repeatable_healthy_and_has_no_return_feature_schema()
    {
        WithDatabase(database =>
        {
            database.Initialize();
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();

            cmd.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", Convert.ToString(cmd.ExecuteScalar()));
            cmd.CommandText = "PRAGMA foreign_keys;";
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", Convert.ToString(cmd.ExecuteScalar()), ignoreCase: true);

            var required = new[]
            {
                "products", "variants", "sales", "sale_lines", "sale_payments",
                "stock_movements", "app_users", "shift_sessions", "customers",
                "customer_ledger", "payment_methods", "recovery_cache",
                "purchase_receipts", "supplier_ledger", "audit_log"
            };
            foreach (var table in required)
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$name", table);
                Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
            }

            foreach (var removedTable in new[]
            {
                "sales_returns", "sales_return_lines", "sales_exchange_lines", "return_settlements"
            })
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$name", removedTable);
                Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
            }

            cmd.CommandText = "SELECT COUNT(*) FROM products;";
            Assert.True(Convert.ToInt64(cmd.ExecuteScalar()) >= 5);
            cmd.CommandText = "SELECT COUNT(*) FROM variants;";
            Assert.True(Convert.ToInt64(cmd.ExecuteScalar()) >= 5);

            var methods = new PaymentMethodService(database).GetAll();
            Assert.Contains(methods, x => x.MethodId == "cash" && x.IsActive);
            Assert.Contains(methods, x => x.MethodId == "card" && x.IsActive);
            Assert.Contains(methods, x => x.MethodId == "store_credit" && x.IsActive);
        });
    }

    [Fact]
    public void Mixed_provider_and_store_credit_payment_is_idempotent_and_keeps_ledgers_separate()
    {
        WithDatabase(database =>
        {
            var (userId, customerId, shiftId) = CreateContext(database);
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("دیجی‌پی آزمون", "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 3);

            // Keep the two credit allocations deliberately different: the ledger stores only the
            // store-credit debt, so equal amounts would make the provider-credit assertion ambiguous.
            var providerAmount = 1L;
            var storeCreditAmount = 2L;
            var cashAmount = variant.SalePriceToman - providerAmount - storeCreditAmount;
            var sales = new SalesService(database);
            var payments = new[]
            {
                new PaymentAllocation("نقدی", cashAmount, "cash"),
                new PaymentAllocation("نسیه", storeCreditAmount, "store_credit"),
                new PaymentAllocation(provider.Title, providerAmount, provider.MethodId)
            };

            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, "stage61-mixed-001",
                customerId, shiftId, "qa-stage61");

            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='debt' AND amount_toman=$amount;";
                cmd.Parameters.AddWithValue("$customer", customerId);
                cmd.Parameters.AddWithValue("$amount", storeCreditAmount);
                Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='debt' AND amount_toman=$amount;";
                cmd.Parameters.AddWithValue("$customer", customerId);
                cmd.Parameters.AddWithValue("$amount", providerAmount);
                Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice);";
                cmd.Parameters.AddWithValue("$invoice", invoice);
                Assert.Equal(3L, Convert.ToInt64(cmd.ExecuteScalar()));

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT status FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice) AND method_id=$method;";
                cmd.Parameters.AddWithValue("$invoice", invoice);
                cmd.Parameters.AddWithValue("$method", provider.MethodId);
                Assert.Equal("ثبت_دستی_در_انتظار_تأیید_ارائه‌دهنده", Convert.ToString(cmd.ExecuteScalar()));
            }

            using (var db = database.OpenConnection())
            using (var close = db.CreateCommand())
            {
                close.CommandText = "UPDATE shift_sessions SET status='closed',closed_by='qa-stage61',closed_at=CURRENT_TIMESTAMP WHERE id=$id;";
                close.Parameters.AddWithValue("$id", shiftId);
                Assert.Equal(1, close.ExecuteNonQuery());
            }

            var replay = sales.CommitSale(
                [new CartLine { Variant = variant }],
                0,
                [payments[2], payments[1], payments[0]],
                "stage61-mixed-001",
                customerId,
                shiftId,
                "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-mixed-001';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-mixed-001') AND entry_type='debt';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Insufficient_stock_rolls_back_sale_payment_stock_movement_and_audit()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=2;");
            var variant = LoadVariant(database, 2);
            var sales = new SalesService(database);

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }],
                0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                "stage61-no-stock-001",
                shiftId: shiftId,
                createdBy: "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-no-stock-001';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id IN (SELECT id FROM sales WHERE operation_key='stage61-no-stock-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE variant_id=2 AND movement_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND actor='qa-stage61';"));
        });
    }

    [Fact]
    public void Disabled_provider_method_is_rejected_for_new_sales_without_persistence()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("اسنپ‌پی آزمون", "qa-manager");
            registry.SetActive(provider.MethodId, false, "qa-manager");
            var variant = LoadVariant(database, 3);

            Assert.Throws<InvalidOperationException>(() => new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }],
                0,
                [new PaymentAllocation(provider.Title, variant.SalePriceToman, provider.MethodId)],
                "stage61-disabled-provider-001",
                shiftId: shiftId,
                createdBy: "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-disabled-provider-001';"));
        });
    }

    private static (long UserId, long CustomerId, long ShiftId) CreateContext(PosDatabase database)
    {
        using var db = database.OpenConnection();
        using var user = db.CreateCommand();
        user.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-stage61','QA Stage61','qa-only','seller',1); SELECT last_insert_rowid();";
        var userId = Convert.ToInt64(user.ExecuteScalar());

        using var customer = db.CreateCommand();
        customer.CommandText = "INSERT INTO customers(mobile,full_name) VALUES('09000000061','QA Stage61 Customer'); SELECT last_insert_rowid();";
        var customerId = Convert.ToInt64(customer.ExecuteScalar());

        using var shift = db.CreateCommand();
        shift.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) VALUES($user,'qa-stage61',0); SELECT last_insert_rowid();";
        shift.Parameters.AddWithValue("$user", userId);
        var shiftId = Convert.ToInt64(shift.ExecuteScalar());
        return (userId, customerId, shiftId);
    }

    private static ProductVariant LoadVariant(PosDatabase database, long id)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT v.id,v.product_id,p.name,v.barcode,v.size,v.color,
                   v.sale_price_toman,v.stock_quantity
            FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read(), $"Seed variant {id} not found.");
        return new ProductVariant(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt64(6), reader.GetInt32(7));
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

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-integration-{Guid.NewGuid():N}.db");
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
