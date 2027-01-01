using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class PaymentMethodRegistryTests
{
    [Fact]
    public void Initialize_seeds_stable_system_payment_methods()
    {
        WithDatabase(database =>
        {
            var methods = new PaymentMethodService(database).GetAll();
            Assert.Collection(methods,
                x => { Assert.Equal("cash", x.MethodId); Assert.Equal("نقدی", x.Title); Assert.Equal("cash", x.MethodGroup); },
                x => { Assert.Equal("card", x.MethodId); Assert.Equal("کارتخوان", x.Title); Assert.Equal("card", x.MethodGroup); },
                x => { Assert.Equal("card_transfer", x.MethodId); Assert.Equal("کارت‌به‌کارت", x.Title); Assert.Equal("card", x.MethodGroup); },
                x => { Assert.Equal("store_credit", x.MethodId); Assert.Equal("نسیه", x.Title); Assert.Equal("store_credit", x.MethodGroup); });
        });
    }

    [Fact]
    public void Resolve_rejects_null_or_malformed_payment_allocations()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);

            Assert.Throws<ArgumentNullException>(() => service.Resolve(null!));
            Assert.Throws<InvalidOperationException>(() => service.Resolve(new PaymentAllocation(" ", 100)));
            Assert.Throws<InvalidOperationException>(() => service.Resolve(new PaymentAllocation("نقدی", 100, " ")));
            Assert.Throws<InvalidOperationException>(() => service.Resolve(new PaymentAllocation("نقدی", 100, new string('x', 129))));
        });
    }

    [Fact]
    public void Manager_can_add_four_provider_methods_without_a_fixed_limit()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            foreach (var name in new[] { "دیجی‌پی", "اسنپ‌پی", "اعتبارینو", "پرداخت اقساطی فروشگاه" })
                service.AddProviderCreditMethod(name, ManagerSession(database));
            var providers = service.GetAll().Where(x => x.MethodGroup == "provider_credit").ToArray();
            Assert.Equal(4, providers.Length);
            Assert.Equal(8, service.GetActive().Count);
            Assert.All(providers, x => Assert.StartsWith("provider-credit:", x.MethodId));
        });
    }

    [Fact]
    public void Rename_and_deactivate_keep_stable_identity()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var created = service.AddProviderCreditMethod("دیجی‌پی", ManagerSession(database));
            service.Rename(created.MethodId, "دیجی‌پی اقساطی", ManagerSession(database));
            service.SetActive(created.MethodId, false, ManagerSession(database));
            var stored = service.GetAll().Single(x => x.MethodId == created.MethodId);
            Assert.Equal("دیجی‌پی اقساطی", stored.Title);
            Assert.False(stored.IsActive);
            Assert.DoesNotContain(service.GetActive(), x => x.MethodId == created.MethodId);
        });
    }

    [Fact]
    public void Payment_method_titles_must_be_unique_on_add_and_rename()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var manager = ManagerSession(database);
            var first = service.AddProviderCreditMethod("Provider Pay", manager);

            Assert.Throws<InvalidOperationException>(() =>
                service.AddProviderCreditMethod("provider pay", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.Rename(first.MethodId, "نقدی", manager));

            var providers = service.GetAll().Where(x => x.MethodGroup == "provider_credit").ToArray();
            Assert.Single(providers);
            Assert.Equal("Provider Pay", providers[0].Title);
            using var db = database.OpenConnection();
            using var audit = db.CreateCommand();
            audit.CommandText = "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method'";
            Assert.Equal(1L, Convert.ToInt64(audit.ExecuteScalar()));
        });
    }

    [Fact]
    public void Registry_rejects_disabling_the_last_active_method()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            service.SetActive("card", false, ManagerSession(database));
            service.SetActive("card_transfer", false, ManagerSession(database));
            service.SetActive("store_credit", false, ManagerSession(database));
            Assert.Throws<InvalidOperationException>(() => service.SetActive("cash", false, ManagerSession(database)));
            Assert.Single(service.GetActive());
        });
    }

    [Fact]
    public void Store_credit_deduction_uses_one_payment_method_in_fixed_priority_order()
    {
        var allMethods = new[]
        {
            ("cash", "cash", 9000L), ("card_transfer", "card", 8000L), ("card", "card", 10000L)
        };
        Assert.True(PaymentWindow.TryCalculateCreditOffset(allMethods, 5000, out var source, out var remaining));
        Assert.Equal("card", source);
        Assert.Equal(5000L, remaining);

        var withoutEnoughCardReader = new[]
        {
            ("cash", "cash", 9000L), ("card_transfer", "card", 8000L), ("card", "card", 1000L)
        };
        Assert.True(PaymentWindow.TryCalculateCreditOffset(withoutEnoughCardReader, 5000, out source, out remaining));
        Assert.Equal("card_transfer", source);
        Assert.Equal(3000L, remaining);

        var cashOnlyCanCover = new[]
        {
            ("cash", "cash", 9000L), ("card_transfer", "card", 1000L), ("card", "card", 500L)
        };
        Assert.True(PaymentWindow.TryCalculateCreditOffset(cashOnlyCanCover, 5000, out source, out remaining));
        Assert.Equal("cash", source);
        Assert.Equal(4000L, remaining);

        var noSingleMethodCanCover = new[]
        {
            ("cash", "cash", 1000L), ("card_transfer", "card", 2000L), ("card", "card", 3000L)
        };
        Assert.False(PaymentWindow.TryCalculateCreditOffset(noSingleMethodCanCover, 5000, out source, out remaining));
        Assert.Null(source);
        Assert.Equal(0L, remaining);

        var manuallyEditedSource = new[]
        {
            ("card", "card", 7000L), ("card_transfer", "card", 8000L), ("cash", "cash", 9000L)
        };
        Assert.True(PaymentWindow.TryCalculateCreditOffsetDelta(manuallyEditedSource, 1000, "card", out source, out remaining));
        Assert.Equal("card", source);
        Assert.Equal(6000L, remaining);

        var selectedSourceCannotCoverDelta = new[]
        {
            ("card", "card", 500L), ("card_transfer", "card", 8000L), ("cash", "cash", 9000L)
        };
        Assert.False(PaymentWindow.TryCalculateCreditOffsetDelta(selectedSourceCannotCoverDelta, 1000, "card", out source, out remaining));
        Assert.Equal("card", source);
        Assert.Equal(0L, remaining);
    }

    [Fact]
    public void Invoice_numbers_are_six_digit_sequential_idempotent_and_reusable_when_last_reservation_is_released()
    {
        WithDatabase(database =>
        {
            var service = new InvoiceNumberService(database);
            Assert.Equal("000001", service.Reserve("cart-one"));
            Assert.Equal("000001", service.Reserve("cart-one"));
            Assert.Equal("000002", service.Reserve("cart-two"));
            service.Release("cart-two");
            Assert.Equal("000002", service.Reserve("cart-three"));
        });
    }

    [Fact]
    public void Invoice_sequence_migrates_forward_past_existing_numeric_invoices()
    {
        WithDatabase(database =>
        {
            using (var db = database.OpenConnection())
            using (var insert = db.CreateCommand())
            {
                insert.CommandText = "INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman) VALUES('legacy-number-7','000007',0,0,0,'legacy',0)";
                insert.ExecuteNonQuery();
            }

            database.Initialize();

            Assert.Equal("000008", new InvoiceNumberService(database).Reserve("new-cart-after-upgrade"));
        });
    }

    [Fact]
    public void Provider_credit_sale_does_not_create_store_customer_debt()
    {
        WithDatabase(database =>
        {
            long userId, customerId, shiftId;
            using (var db = database.OpenConnection())
            {
                using (var user = db.CreateCommand())
                {
                    user.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('seller-pay','فروشنده','hash','seller',1); SELECT last_insert_rowid();";
                    userId = Convert.ToInt64(user.ExecuteScalar());
                }
                using (var customer = db.CreateCommand())
                {
                    customer.CommandText = "INSERT INTO customers(mobile,full_name) VALUES('09120000001','مشتری آزمون'); SELECT last_insert_rowid();";
                    customerId = Convert.ToInt64(customer.ExecuteScalar());
                }
                using (var shift = db.CreateCommand())
                {
                    shift.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) VALUES($user,'seller-pay',0); SELECT last_insert_rowid();";
                    shift.Parameters.AddWithValue("$user", userId); shiftId = Convert.ToInt64(shift.ExecuteScalar());
                }
            }

            var method = new PaymentMethodService(database).AddProviderCreditMethod("دیجی‌پی", ManagerSession(database));
            ProductVariant variant;
            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT v.id,v.product_id,p.name,v.barcode,v.size,v.color,v.sale_price_toman,v.stock_quantity FROM variants v JOIN products p ON p.id=v.product_id LIMIT 1";
                using var r = cmd.ExecuteReader(); Assert.True(r.Read());
                variant = new ProductVariant(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetString(3),
                    r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetInt64(6),r.GetInt32(7));
            }
            var line = new CartLine { Variant = variant };
            Assert.Equal("000001", new InvoiceNumberService(database).Reserve("provider-credit-test"));
            var invoice = new SalesService(database).CommitSale(
                new[] { line }, 0,
                new[] { new PaymentAllocation(method.Title, variant.SalePriceToman, method.MethodId) },
                "provider-credit-test", customerId, shiftId, "seller-pay");
            Assert.Equal("000001", invoice);

            using var verify = database.OpenConnection();
            using var debt = verify.CreateCommand();
            debt.CommandText = "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='debt'";
            debt.Parameters.AddWithValue("$customer", customerId);
            Assert.Equal(0L, Convert.ToInt64(debt.ExecuteScalar()));
            using var payment = verify.CreateCommand();
            payment.CommandText = "SELECT method_id,status FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice)";
            payment.Parameters.AddWithValue("$invoice", invoice);
            using var result = payment.ExecuteReader();
            Assert.True(result.Read());
            Assert.Equal(method.MethodId, result.GetString(0));
            Assert.Equal("ثبت_دستی_در_انتظار_تأیید_ارائه‌دهنده", result.GetString(1));
        });
    }

    [Theory]
    [InlineData("0", 1, 0, "500000", 315000L, true, 500000L)]
    [InlineData("0", 1, 0, "50000", 315000L, false, 50000L)]
    [InlineData("315000", 0, 6, "2000000", 315000L, true, 2000000L)]
    [InlineData("0", 1, 0, "200000", 315000L, false, 200000L)]
    [InlineData("0", 1, 0, "999999999999999999999", 315000L, true, long.MaxValue)]
    public void Payment_input_is_rejected_before_it_changes_the_text(
        string current, int selectionStart, int selectionLength, string incoming,
        long maximum, bool expectedReject, long expectedAmount)
    {
        var rejected = PaymentWindow.WouldExceedAmountLimit(
            current, selectionStart, selectionLength, incoming, maximum, out var proposed);
        Assert.Equal(expectedReject, rejected);
        Assert.Equal(expectedAmount, proposed);
    }
    [Fact]
    public void Payment_remaining_amount_rejects_overallocation_and_returns_exact_residual()
    {
        Assert.True(PaymentWindow.TryCalculateRemainingAmount(315000, new[] { 200000L }, out var remaining));
        Assert.Equal(115000L, remaining);
        Assert.True(PaymentWindow.TryCalculateRemainingAmount(315000, new[] { 50000L, 20000L }, out remaining));
        Assert.Equal(245000L, remaining);
        Assert.False(PaymentWindow.TryCalculateRemainingAmount(315000, new[] { 315001L }, out remaining));
        Assert.Equal(0L, remaining);
    }
    [Theory]
    [InlineData(500000L, 315000L, 315000L)]
    [InlineData(50000L, 315000L, 50000L)]
    [InlineData(50000L, 0L, 0L)]
    [InlineData(-1L, 315000L, 0L)]
    public void Payment_amount_is_clamped_to_the_remaining_invoice_limit(long requested, long maximum, long expected)
    {
        Assert.Equal(expected, PaymentWindow.ClampAmountToMaximum(requested, maximum));
    }
    [Theory]
    [InlineData("۱۲۳٬۴۵۶", 123456L)]
    [InlineData("١٢٣٬٤٥٦", 123456L)]
    [InlineData("1,234", 1234L)]
    [InlineData("  987  ", 987L)]
    [InlineData("", 0L)]
    public void Payment_amount_parser_accepts_local_digits_and_group_separators(string input, long expected)
    {
        Assert.True(PaymentWindow.TryParseAmount(input, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("-100")]
    [InlineData("12.5")]
    [InlineData("abc")]
    [InlineData("1٬2x")]
    [InlineData("٬")]
    [InlineData("1,2")]
    [InlineData("12,34")]
    [InlineData("1234,567")]
    [InlineData("1,,234")]
    [InlineData(",123")]
    [InlineData("1,234٬567")]
    [InlineData("1 234")]
    public void Payment_amount_parser_rejects_invalid_or_ambiguous_values(string input)
    {
        Assert.False(PaymentWindow.TryParseAmount(input, out _));
    }

    [Fact]
    public void Payment_amount_parser_rejects_values_outside_int64_range()
    {
        Assert.False(PaymentWindow.TryParseAmount("۹۲۲۳۳۷۲۰۳۶۸۵۴۷۷۵۸۰۸", out _));
    }

    [Fact]
    public void Payment_amount_sum_detects_overflow_without_throwing()
    {
        Assert.False(PaymentWindow.TrySumAmounts(new[] { long.MaxValue, 1L }, out var total));
        Assert.Equal(0L, total);
        Assert.True(PaymentWindow.TrySumAmounts(new[] { 123L, 456L }, out total));
        Assert.Equal(579L, total);
    }

    [Fact]
    public void Add_provider_method_rejects_all_untrusted_sessions_without_database_or_audit_changes()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var beforeMethods = service.GetAll().Select(x => x.MethodId).ToArray();
            var beforeAudit = PaymentMethodAuditCount(database);

            foreach (var actor in UnauthorizedPaymentMethodActors(database))
                Assert.Throws<UnauthorizedAccessException>(() =>
                    service.AddProviderCreditMethod("Unauthorized Provider", actor));

            Assert.Equal(beforeMethods, service.GetAll().Select(x => x.MethodId).ToArray());
            Assert.Equal(beforeAudit, PaymentMethodAuditCount(database));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM payment_methods WHERE title='Unauthorized Provider';"));
        });
    }

    [Fact]
    public void Rename_payment_method_rejects_all_untrusted_sessions_without_database_or_audit_changes()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var manager = ManagerSession(database);
            var provider = service.AddProviderCreditMethod("Original Provider", manager);
            var beforeAudit = PaymentMethodAuditCount(database);

            foreach (var actor in UnauthorizedPaymentMethodActors(database))
                Assert.Throws<UnauthorizedAccessException>(() =>
                    service.Rename(provider.MethodId, "Unauthorized Rename", actor));

            var stored = Assert.Single(service.GetAll(), x => x.MethodId == provider.MethodId);
            Assert.Equal("Original Provider", stored.Title);
            Assert.Equal(beforeAudit, PaymentMethodAuditCount(database));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM payment_methods WHERE title='Unauthorized Rename';"));
        });
    }

    [Fact]
    public void Set_active_payment_method_rejects_all_untrusted_sessions_without_database_or_audit_changes()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var provider = service.AddProviderCreditMethod("Provider Active State", ManagerSession(database));
            var beforeAudit = PaymentMethodAuditCount(database);

            foreach (var actor in UnauthorizedPaymentMethodActors(database))
                Assert.Throws<UnauthorizedAccessException>(() =>
                    service.SetActive(provider.MethodId, false, actor));

            var stored = Assert.Single(service.GetAll(), x => x.MethodId == provider.MethodId);
            Assert.True(stored.IsActive);
            Assert.Equal(beforeAudit, PaymentMethodAuditCount(database));
            Assert.Equal(1L, Scalar(database,
                "SELECT is_active FROM payment_methods WHERE method_id='" + provider.MethodId + "';"));
        });
    }

    [Fact]
    public void Move_payment_method_rejects_all_untrusted_sessions_without_database_or_audit_changes()
    {
        WithDatabase(database =>
        {
            var service = new PaymentMethodService(database);
            var provider = service.AddProviderCreditMethod("Provider Sort State", ManagerSession(database));
            var beforeOrder = service.GetAll().Select(x => (x.MethodId, x.SortOrder)).ToArray();
            var beforeAudit = PaymentMethodAuditCount(database);

            foreach (var actor in UnauthorizedPaymentMethodActors(database))
                Assert.Throws<UnauthorizedAccessException>(() =>
                    service.Move(provider.MethodId, -1, actor));

            Assert.Equal(beforeOrder, service.GetAll().Select(x => (x.MethodId, x.SortOrder)).ToArray());
            Assert.Equal(beforeAudit, PaymentMethodAuditCount(database));
        });
    }

    private static UserSession[] UnauthorizedPaymentMethodActors(PosDatabase database)
    {
        var manager = ManagerSession(database);
        long sellerId;
        using (var db = database.OpenConnection())
        using (var seller = db.CreateCommand())
        {
            seller.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('seller-pay','QA Seller','hash','seller',1); SELECT last_insert_rowid();";
            sellerId = Convert.ToInt64(seller.ExecuteScalar());
        }

        using (var db = database.OpenConnection())
        using (var disableManager = db.CreateCommand())
        {
            disableManager.CommandText = "UPDATE app_users SET is_active=0 WHERE id=$id";
            disableManager.Parameters.AddWithValue("$id", manager.UserId);
            Assert.Equal(1, disableManager.ExecuteNonQuery());
        }

        return
        [
            new UserSession(sellerId, "seller-pay", "QA Seller", "seller"),
            new UserSession(sellerId, "seller-pay", "QA Seller", "manager"),
            new UserSession(sellerId, manager.Username, manager.DisplayName, "manager"),
            new UserSession(manager.UserId, "forged-manager", manager.DisplayName, "manager"),
            manager
        ];
    }

    private static long PaymentMethodAuditCount(PosDatabase database) =>
        Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

    private static long Scalar(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static UserSession ManagerSession(PosDatabase database)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,username,display_name,role FROM app_users WHERE username='manager-test' AND is_active=1";
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read(), "Active manager test user not found.");
        return new UserSession(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    private static void WithDatabase(Action<PosDatabase> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-payment-methods-{Guid.NewGuid():N}.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var database = new PosDatabase();
            database.Initialize();
            using (var db = database.OpenConnection())
            using (var manager = db.CreateCommand())
            {
                manager.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('manager-test','QA Manager','qa-only','manager',1);";
                manager.ExecuteNonQuery();
            }
            action(database);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            var connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
            using (var poolConnection = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(poolConnection);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = path + suffix; if (File.Exists(file)) File.Delete(file);
            }
        }
    }
}
