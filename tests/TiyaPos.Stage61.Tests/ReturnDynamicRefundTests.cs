using Microsoft.Data.Sqlite;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class ReturnDynamicRefundTests
{
    [Theory]
    [InlineData("card", false, "ثبت_دستی")]
    [InlineData("cash", true, "ثبت_دستی")]
    [InlineData("provider_credit", false, "در انتظار تأیید ارائه‌دهنده")]
    public void Commit_refund_records_selected_method_without_misclassifying_cash_flow(
        string methodGroup, bool expectsCashOut, string expectedStatus)
    {
        WithScenario((database, actor, saleId, saleLineId, customerId, shiftId) =>
        {
            string methodId;
            string methodTitle;
            if (methodGroup == "provider_credit")
            {
                var provider = new PaymentMethodService(database)
                    .AddProviderCreditMethod("درگاه اعتباری آزمون", "manager-test");
                methodId = provider.MethodId;
                methodTitle = provider.Title;
            }
            else
            {
                methodId = methodGroup;
                methodTitle = methodGroup == "cash" ? "نقدی" : "کارتخوان";
            }

            var service = new ReturnsService(database);
            var operationKey = "return-dynamic-" + Guid.NewGuid().ToString("N");
            var result = service.Commit(
                saleId,
                new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(),
                "نقدی",
                operationKey,
                actor,
                methodId,
                methodTitle,
                "REF-RETURN-001");

            Assert.Equal(3000, result.DebtAppliedToman);
            Assert.Equal(7000, result.ExcessToman);
            Assert.Equal(methodTitle, result.ExcessMethod);

            using (var db = database.OpenConnection())
            {
                using var allocation = db.CreateCommand();
                allocation.CommandText = """
                    SELECT excess_method_id,excess_method_title,settlement_status,reference
                    FROM return_customer_allocations WHERE return_id=$return
                    """;
                allocation.Parameters.AddWithValue("$return", result.ReturnId);
                using var row = allocation.ExecuteReader();
                Assert.True(row.Read());
                Assert.Equal(methodId, row.GetString(0));
                Assert.Equal(methodTitle, row.GetString(1));
                Assert.Equal(expectedStatus, row.GetString(2));
                Assert.Equal("REF-RETURN-001", row.GetString(3));

                using var settlement = db.CreateCommand();
                settlement.CommandText = """
                    SELECT method_id,method,amount_toman,status,reference
                    FROM return_settlements WHERE return_id=$return
                    """;
                settlement.Parameters.AddWithValue("$return", result.ReturnId);
                using var settled = settlement.ExecuteReader();
                Assert.True(settled.Read());
                Assert.Equal(methodId, settled.GetString(0));
                Assert.Equal(methodTitle, settled.GetString(1));
                Assert.Equal(7000, settled.GetInt64(2));
                Assert.Equal(expectedStatus, settled.GetString(3));
                Assert.Equal("REF-RETURN-001", settled.GetString(4));

                using var cash = db.CreateCommand();
                cash.CommandText = "SELECT COUNT(*) FROM shift_cash_movements WHERE movement_type='cash_out'";
                Assert.Equal(expectsCashOut ? 1L : 0L, Convert.ToInt64(cash.ExecuteScalar()));

                using var debtPayments = db.CreateCommand();
                debtPayments.CommandText = "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='payment'";
                debtPayments.Parameters.AddWithValue("$customer", customerId);
                Assert.Equal(1L, Convert.ToInt64(debtPayments.ExecuteScalar()));
            }

            // An exact retry must return the original result without posting a second
            // debt payment, refund allocation, settlement, or cash movement.
            var replay = service.Commit(
                saleId,
                new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(),
                "نقدی",
                operationKey,
                actor,
                methodId,
                methodTitle,
                "REF-RETURN-001");
            Assert.Equal(result.ReturnId, replay.ReturnId);

            using (var db = database.OpenConnection())
            {
                using var counts = db.CreateCommand();
                counts.CommandText = """
                    SELECT
                      (SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='payment'),
                      (SELECT COUNT(*) FROM return_customer_allocations),
                      (SELECT COUNT(*) FROM return_settlements),
                      (SELECT COUNT(*) FROM shift_cash_movements WHERE movement_type='cash_out')
                    """;
                counts.Parameters.AddWithValue("$customer", customerId);
                using var row = counts.ExecuteReader();
                Assert.True(row.Read());
                Assert.Equal(1, row.GetInt32(0));
                Assert.Equal(1, row.GetInt32(1));
                Assert.Equal(1, row.GetInt32(2));
                Assert.Equal(expectsCashOut ? 1 : 0, row.GetInt32(3));
            }
        });
    }


    [Fact]
    public void Idempotency_rejects_changed_provider_method_and_reference()
    {
        WithScenario((database, actor, saleId, saleLineId, customerId, shiftId) =>
        {
            var methods = new PaymentMethodService(database);
            var first = methods.AddProviderCreditMethod("اعتباری اول", "manager-test");
            var second = methods.AddProviderCreditMethod("اعتباری دوم", "manager-test");
            var service = new ReturnsService(database);
            var key = "return-payload-" + Guid.NewGuid().ToString("N");

            var original = service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                first.MethodId, first.Title, "REF-ORIGINAL");

            Assert.Throws<InvalidOperationException>(() => service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                second.MethodId, second.Title, "REF-ORIGINAL"));

            Assert.Throws<InvalidOperationException>(() => service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                first.MethodId, first.Title, "REF-CHANGED"));

            using var db = database.OpenConnection();
            using var counts = db.CreateCommand();
            counts.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM sales_returns),
                  (SELECT COUNT(*) FROM return_customer_allocations),
                  (SELECT COUNT(*) FROM return_settlements),
                  (SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='payment')
                """;
            counts.Parameters.AddWithValue("$customer", customerId);
            using var row = counts.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal(1, row.GetInt32(0));
            Assert.Equal(1, row.GetInt32(1));
            Assert.Equal(1, row.GetInt32(2));
            Assert.Equal(1, row.GetInt32(3));
            Assert.Equal(original.ReturnId, Convert.ToInt64(
                new ReturnsService(database).Commit(
                    saleId, new[] { (saleLineId, 1, false) },
                    Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                    first.MethodId, first.Title, "REF-ORIGINAL").ReturnId));
        });
    }

    [Fact]
    public void Inactive_provider_method_is_rejected_without_partial_return_postings()
    {
        WithScenario((database, actor, saleId, saleLineId, customerId, shiftId) =>
        {
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("اعتباری غیرفعال", "manager-test");
            methods.SetActive(provider.MethodId, false, "manager-test");

            var service = new ReturnsService(database);
            Assert.Throws<InvalidOperationException>(() => service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی",
                "return-inactive-" + Guid.NewGuid().ToString("N"), actor,
                provider.MethodId, provider.Title, "REF-INACTIVE"));

            using var db = database.OpenConnection();
            using var counts = db.CreateCommand();
            counts.CommandText = """
                SELECT
                  (SELECT COUNT(*) FROM sales_returns),
                  (SELECT COUNT(*) FROM return_customer_allocations),
                  (SELECT COUNT(*) FROM return_settlements),
                  (SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='payment'),
                  (SELECT COUNT(*) FROM shift_cash_movements WHERE movement_type='cash_out')
                """;
            counts.Parameters.AddWithValue("$customer", customerId);
            using var row = counts.ExecuteReader();
            Assert.True(row.Read());
            for (var i = 0; i < 5; i++) Assert.Equal(0, row.GetInt32(i));
        });
    }

    [Fact]
    public void Provider_method_rename_preserves_original_refund_snapshot_for_idempotent_replay()
    {
        WithScenario((database, actor, saleId, saleLineId, customerId, shiftId) =>
        {
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("اعتباری با عنوان اولیه", "manager-test");
            var service = new ReturnsService(database);
            var key = "return-rename-" + Guid.NewGuid().ToString("N");
            var original = service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                provider.MethodId, provider.Title, "REF-RENAME");

            methods.Rename(provider.MethodId, "اعتباری با عنوان جدید", "manager-test");

            var replay = service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                provider.MethodId, provider.Title, "REF-RENAME");
            Assert.Equal(original.ReturnId, replay.ReturnId);
            Assert.Equal(provider.Title, replay.ExcessMethod);

            Assert.Throws<InvalidOperationException>(() => service.Commit(
                saleId, new[] { (saleLineId, 1, false) },
                Array.Empty<(long VariantId, int Quantity)>(), "نقدی", key, actor,
                provider.MethodId, "اعتباری با عنوان جدید", "REF-RENAME"));
        });
    }

    private static void WithScenario(Action<PosDatabase, UserSession, long, long, long, long> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-return-refund-{Guid.NewGuid():N}.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var database = new PosDatabase();
            database.Initialize();

            long userId, customerId, saleId, saleLineId, variantId, shiftId;
            using (var db = database.OpenConnection())
            {
                using (var user = db.CreateCommand())
                {
                    user.CommandText = """
                        INSERT INTO app_users(username,display_name,password_hash,role,is_active)
                        VALUES('seller-return-test','فروشنده آزمون','test-hash','seller',1);
                        SELECT last_insert_rowid();
                        """;
                    userId = Convert.ToInt64(user.ExecuteScalar());
                }
                using (var customer = db.CreateCommand())
                {
                    customer.CommandText = """
                        INSERT INTO customers(mobile,full_name) VALUES('09129990001','مشتری مرجوعی');
                        SELECT last_insert_rowid();
                        """;
                    customerId = Convert.ToInt64(customer.ExecuteScalar());
                }
                using (var variant = db.CreateCommand())
                {
                    variant.CommandText = "SELECT id FROM variants ORDER BY id LIMIT 1";
                    variantId = Convert.ToInt64(variant.ExecuteScalar());
                }
                using (var shift = db.CreateCommand())
                {
                    shift.CommandText = """
                        INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,note)
                        VALUES($user,'seller-return-test',100000,'refund test');
                        SELECT last_insert_rowid();
                        """;
                    shift.Parameters.AddWithValue("$user", userId);
                    shiftId = Convert.ToInt64(shift.ExecuteScalar());
                }
                using (var sale = db.CreateCommand())
                {
                    sale.CommandText = """
                        INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,
                                          payment_method,received_toman,created_by,shift_id,customer_id)
                        VALUES('credit-sale-test','RET-TEST-001',10000,0,10000,'نسیه',0,
                               'seller-return-test',$shift,$customer);
                        SELECT last_insert_rowid();
                        """;
                    sale.Parameters.AddWithValue("$shift", shiftId);
                    sale.Parameters.AddWithValue("$customer", customerId);
                    saleId = Convert.ToInt64(sale.ExecuteScalar());
                }
                using (var line = db.CreateCommand())
                {
                    line.CommandText = """
                        INSERT INTO sale_lines(sale_id,variant_id,product_name_snapshot,barcode_snapshot,
                                               size_snapshot,color_snapshot,quantity,unit_price_toman,line_total_toman)
                        SELECT $sale,id,'کالای آزمون',barcode,size,color,1,10000,10000
                        FROM variants WHERE id=$variant;
                        SELECT last_insert_rowid();
                        """;
                    line.Parameters.AddWithValue("$sale", saleId);
                    line.Parameters.AddWithValue("$variant", variantId);
                    saleLineId = Convert.ToInt64(line.ExecuteScalar());
                }
                using (var payment = db.CreateCommand())
                {
                    payment.CommandText = """
                        INSERT INTO sale_payments(sale_id,method_id,method,amount_toman,status)
                        VALUES($sale,'store_credit','نسیه',10000,'ثبت_دستی')
                        """;
                    payment.Parameters.AddWithValue("$sale", saleId);
                    payment.ExecuteNonQuery();
                }
                using (var debt = db.CreateCommand())
                {
                    debt.CommandText = """
                        INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note)
                        VALUES($customer,$sale,'debt',3000,'بدهی قبلی مشتری')
                        """;
                    debt.Parameters.AddWithValue("$customer", customerId);
                    debt.Parameters.AddWithValue("$sale", saleId);
                    debt.ExecuteNonQuery();
                }
            }

            action(database,
                new UserSession(userId, "seller-return-test", "فروشنده آزمون", "seller"),
                saleId, saleLineId, customerId, shiftId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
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
