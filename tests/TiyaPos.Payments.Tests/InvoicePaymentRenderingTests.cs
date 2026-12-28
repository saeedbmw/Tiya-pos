using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Payments.Tests;

public sealed class InvoicePaymentRenderingTests
{
    [Fact]
    public void Invoice_keeps_provider_names_attached_to_their_payment_amounts_when_header_order_differs()
    {
        WithDatabase(database =>
        {
            var actor = "invoice-" + Guid.NewGuid().ToString("N")[..8];
            using (var db = database.OpenConnection())
            {
                using var user = db.CreateCommand();
                user.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES($user,'Invoice QA','qa-only','seller',1)";
                user.Parameters.AddWithValue("$user", actor);
                user.ExecuteNonQuery();

                using var product = db.CreateCommand();
                product.CommandText = "INSERT INTO products(name) VALUES('Invoice payment QA item'); SELECT last_insert_rowid();";
                var productId = Convert.ToInt64(product.ExecuteScalar());

                using var variant = db.CreateCommand();
                variant.CommandText = "INSERT INTO variants(product_id,barcode,size,color,sale_price_toman,stock_quantity) VALUES($product,'INVOICE-PAYMENT-QA','۵ سال','آبی',1000,2); SELECT last_insert_rowid();";
                variant.Parameters.AddWithValue("$product", productId);
                var variantId = Convert.ToInt64(variant.ExecuteScalar());

                using var shift = db.CreateCommand();
                shift.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) SELECT id,$actor,0 FROM app_users WHERE username=$actor; SELECT last_insert_rowid();";
                shift.Parameters.AddWithValue("$actor", actor);
                var shiftId = Convert.ToInt64(shift.ExecuteScalar());

                var settings = new StoreSettingsService(database);
                settings.Save(StoreSettingsService.Defaults with
                {
                    CreditPaymentMethods =
                    [
                        new CreditPaymentMethod("provider-snap", "اسنپ‌پی", true, 0),
                        new CreditPaymentMethod("provider-digi", "دیجی‌پی", true, 1)
                    ]
                }, "manager-test", 0);

                var item = new ProductVariant(variantId, productId, "Invoice payment QA item",
                    "INVOICE-PAYMENT-QA", "۵ سال", "آبی", 1000, 2);
                var invoice = new SalesService(database).CommitSale(
                    [new CartLine { Variant = item }], 0,
                    [
                        new PaymentAllocation("اسنپ‌پی", 600, "provider-snap"),
                        new PaymentAllocation("دیجی‌پی", 400, "provider-digi")
                    ],
                    "invoice-provider-order-qa", shiftId: shiftId, createdBy: actor);

                var rendered = new InvoicePdfService(database).LoadInvoice(invoice);
                Assert.Equal(
                    new[] { new InvoicePaymentDocument("اسنپ‌پی", 600), new InvoicePaymentDocument("دیجی‌پی", 400) },
                    rendered.Payments);
            }
        });
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-invoice-qa-{Guid.NewGuid():N}.db");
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
