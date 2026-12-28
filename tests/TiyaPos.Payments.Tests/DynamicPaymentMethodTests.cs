using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Payments.Tests;

public sealed class DynamicPaymentMethodTests
{
    [Fact]
    public void Settings_accept_an_unbounded_provider_list_and_preserve_order_and_state()
    {
        WithDatabase(database =>
        {
            var service = new StoreSettingsService(database);
            var methods = Enumerable.Range(1, 20)
                .Select(i => new CreditPaymentMethod($"provider-{i:00}", $"اعتبار آزمایشی {i}", i != 3, 20 - i))
                .ToArray();

            service.Save(StoreSettingsService.Defaults with { CreditPaymentMethods = methods }, "manager-test", 0);

            var loaded = service.Load().CreditPaymentMethods;
            Assert.Equal(20, loaded.Count);
            Assert.Equal("provider-20", loaded[0].Key);
            Assert.Equal("provider-01", loaded[^1].Key);
            Assert.False(loaded.Single(x => x.Key == "provider-03").Enabled);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='store_settings.updated';"));
        });
    }

    [Theory]
    [InlineData("نقدی")]
    [InlineData("کارتخوان")]
    [InlineData("نسیه")]
    public void Settings_reject_provider_names_reserved_for_system_methods(string name)
    {
        WithDatabase(database =>
        {
            var service = new StoreSettingsService(database);
            var settings = StoreSettingsService.Defaults with
            {
                CreditPaymentMethods = [new CreditPaymentMethod("provider-reserved", name)]
            };
            Assert.Throws<ArgumentException>(() => service.Save(settings, "manager-test", 0));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM store_settings;"));
        });
    }

    [Fact]
    public void Mixed_payment_keeps_provider_credit_separate_from_store_customer_debt_and_replays_once()
    {
        WithDatabase(database =>
        {
            var (customerId, shiftId, actor) = CreateContext(database);
            var settings = new StoreSettingsService(database);
            var provider = new CreditPaymentMethod("provider-digipay", "دیجی‌پی", true, 0);
            settings.Save(StoreSettingsService.Defaults with { CreditPaymentMethods = [provider] }, "manager-test", 0);

            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 200);
            // Keep these amounts distinct so the ledger assertions can distinguish
            // store debt from provider credit without matching the same numeric value.
            var providerAmount = 100L;
            var storeDebtAmount = 50L;
            var cashAmount = variant.SalePriceToman - providerAmount - storeDebtAmount;
            var payments = new[]
            {
                new PaymentAllocation("نقدی", cashAmount),
                new PaymentAllocation("نسیه", storeDebtAmount),
                new PaymentAllocation(provider.Name, providerAmount, provider.Key)
            };
            var sales = new SalesService(database);
            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                "payment-mixed-replay-001", customerId, shiftId, actor);

            Assert.Equal(1L, Scalar(database,
                $"SELECT COUNT(*) FROM customer_ledger WHERE customer_id={customerId} AND entry_type='debt' AND amount_toman={storeDebtAmount};"));
            Assert.Equal(0L, Scalar(database,
                $"SELECT COUNT(*) FROM customer_ledger WHERE customer_id={customerId} AND entry_type='debt' AND amount_toman={providerAmount};"));
            Assert.Equal(3L, Scalar(database,
                $"SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='{invoice}');"));
            Assert.Equal(1L, Scalar(database,
                $"SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='{invoice}') AND provider_key='{provider.Key}' AND provider_name='{provider.Name}' AND method='نسیه' AND status='ثبت_دستی_بدون_تأیید_سرویس';"));

            var replay = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments.Reverse().ToArray(),
                "payment-mixed-replay-001", customerId, shiftId, actor);

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='payment-mixed-replay-001';"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM customer_ledger WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='{invoice}') AND entry_type='debt';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Disabled_provider_is_rejected_without_partial_sale()
    {
        WithDatabase(database =>
        {
            var (_, shiftId, actor) = CreateContext(database);
            var settings = new StoreSettingsService(database);
            var provider = new CreditPaymentMethod("provider-snap", "اسنپ‌پی", false, 0);
            settings.Save(StoreSettingsService.Defaults with { CreditPaymentMethods = [provider] }, "manager-test", 0);
            var variant = LoadVariant(database, 2);

            Assert.Throws<InvalidOperationException>(() => new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation(provider.Name, variant.SalePriceToman, provider.Key)],
                "payment-disabled-001", shiftId: shiftId, createdBy: actor));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='payment-disabled-001';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
        });
    }

    private static (long CustomerId, long ShiftId, string Actor) CreateContext(PosDatabase database)
    {
        var actor = "seller-" + Guid.NewGuid().ToString("N")[..8];
        using var db = database.OpenConnection();
        using var user = db.CreateCommand();
        user.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES($user,'Payment QA','qa-only','seller',1); SELECT last_insert_rowid();";
        user.Parameters.AddWithValue("$user", actor);
        _ = Convert.ToInt64(user.ExecuteScalar());

        using var customer = db.CreateCommand();
        customer.CommandText = "INSERT INTO customers(mobile,full_name) VALUES($mobile,'Payment QA Customer'); SELECT last_insert_rowid();";
        customer.Parameters.AddWithValue("$mobile", "09" + Random.Shared.NextInt64(100000000, 999999999).ToString());
        var customerId = Convert.ToInt64(customer.ExecuteScalar());

        using var shift = db.CreateCommand();
        shift.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) SELECT id,$actor,0 FROM app_users WHERE username=$actor; SELECT last_insert_rowid();";
        shift.Parameters.AddWithValue("$actor", actor);
        var shiftId = Convert.ToInt64(shift.ExecuteScalar());
        return (customerId, shiftId, actor);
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

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-payment-qa-{Guid.NewGuid():N}.db");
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
