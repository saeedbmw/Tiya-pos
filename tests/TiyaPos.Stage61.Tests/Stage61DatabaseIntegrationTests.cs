using System.Globalization;
using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class Stage61DatabaseIntegrationTests
{
    [Fact]
    public void Sales_recovery_restart_restores_original_operation_and_commits_exactly_once()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var discount = variant.SalePriceToman > 1 ? 1L : 0L;
            var operationKey = "stage61-sales-recovery-restart-commit-once";
            var cacheKey = "sales-cart-user-recovery-restart";
            var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 1)],
                discount, operationKey, customerId, "open-cart-recovery-001");

            new RecoveryCacheService(database).Save(cacheKey, "sales-cart", payload);

            // A new service instance represents the application reopening after a restart.
            var restoredCache = new RecoveryCacheService(database);
            var snapshot = Assert.IsType<RecoverySnapshot>(restoredCache.Get(cacheKey));
            var restored = Assert.IsType<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(
                restoredCache.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(snapshot));

            Assert.Equal(operationKey, restored.OperationKey);
            Assert.Equal(customerId, restored.CustomerId);
            Assert.Equal("open-cart-recovery-001", restored.OpenCartId);
            Assert.Equal(discount, restored.DiscountToman);
            Assert.Equal(variant.Id, Assert.Single(restored.Lines).VariantId);

            var sales = new SalesService(database);
            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant, Quantity = 1 }],
                restored.DiscountToman,
                [new PaymentAllocation("نقدی", variant.SalePriceToman - restored.DiscountToman, "cash")],
                TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(restored.OperationKey),
                restored.CustomerId, shiftId, "qa-stage61");

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once';"));
            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once';"));
            Assert.Equal(variant.SalePriceToman - discount, Scalar(database, "SELECT total_toman FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once';"));
            Assert.Equal(customerId, Scalar(database, "SELECT customer_id FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once');"));
            Assert.Equal("qa-stage61", ScalarText(database, "SELECT created_by FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-restart-commit-once');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=" + variant.Id + ";"));
        });
    }

    [Fact]
    public void Sales_recovery_restart_after_commit_clears_stale_snapshot_without_reposting_sale()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var operationKey = "stage61-sales-recovery-committed-stale-cache";
            var cacheKey = "sales-cart-user-committed-stale-cache";
            var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 1)],
                0, operationKey, customerId, null);
            var cacheBeforeCrash = new RecoveryCacheService(database);
            cacheBeforeCrash.Save(cacheKey, "sales-cart", payload);

            var sales = new SalesService(database);
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var committedInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                operationKey, customerId, shiftId, "qa-stage61");

            // Simulate process termination after the sale transaction commits but before cache cleanup.
            var cacheAfterRestart = new RecoveryCacheService(database);
            var staleSnapshot = Assert.IsType<RecoverySnapshot>(cacheAfterRestart.Get(cacheKey));
            var restored = Assert.IsType<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(
                cacheAfterRestart.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(staleSnapshot));
            var alreadyCommittedInvoice = sales.FindCommittedInvoiceByOperationKey(restored.OperationKey);

            Assert.Equal(committedInvoice, alreadyCommittedInvoice);
            cacheAfterRestart.Clear(cacheKey);

            Assert.Null(cacheAfterRestart.Get(cacheKey));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-sales-recovery-committed-stale-cache';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-committed-stale-cache');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-committed-stale-cache');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-sales-recovery-committed-stale-cache');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=" + variant.Id + ";"));
        });
    }

    [Fact]
    public void Sales_recovery_payload_preserves_operation_customer_and_open_cart_identity_and_legacy_payload_remains_compatible()
    {
        const string operationKey = "stage61-recovery-operation-key-001";
        const long customerId = 987;
        const string openCartId = "stage61-open-cart-recovery-001";
        var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
            [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(42, 2)], 150, operationKey, customerId, openCartId);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var restored = System.Text.Json.JsonSerializer.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(json);

        Assert.NotNull(restored);
        Assert.Equal(operationKey, restored.OperationKey);
        Assert.Equal(customerId, restored.CustomerId);
        Assert.Equal(openCartId, restored.OpenCartId);
        Assert.Equal(operationKey, TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(restored.OperationKey));

        var legacy = System.Text.Json.JsonSerializer.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(
            "{\"Lines\":[{\"VariantId\":42,\"Quantity\":2}],\"DiscountToman\":150}");
        Assert.NotNull(legacy);
        Assert.Null(legacy.OperationKey);
        Assert.Null(legacy.CustomerId);
        Assert.Null(legacy.OpenCartId);
        var generated = TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(legacy.OperationKey);
        Assert.Equal(32, generated.Length);
        Assert.NotEqual(operationKey, generated);
    }

    [Fact]
    public void Sales_recovery_checkpoint_replaces_cart_and_discount_but_preserves_operation_identity()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var first = LoadVariant(database, 1);
            var second = LoadVariant(database, 2);
            const string cacheKey = "sales-cart-user-checkpoint-latest";
            const string operationKey = "stage61-sales-checkpoint-stable-operation";
            var cache = new RecoveryCacheService(database);
            cache.Save(cacheKey, "sales-cart",
                new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                    [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(first.Id, 1)], 0, operationKey, customerId, "open-cart-checkpoint"));
            cache.Save(cacheKey, "sales-cart",
                new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                    [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(first.Id, 2),
                     new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(second.Id, 1)],
                    125, operationKey, customerId, "open-cart-checkpoint"));

            var restarted = new RecoveryCacheService(database);
            var snapshot = Assert.IsType<RecoverySnapshot>(restarted.Get(cacheKey));
            var restored = Assert.IsType<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(
                restarted.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(snapshot));
            Assert.Equal(operationKey, restored.OperationKey);
            Assert.Equal(customerId, restored.CustomerId);
            Assert.Equal("open-cart-checkpoint", restored.OpenCartId);
            Assert.Equal(125, restored.DiscountToman);
            Assert.Collection(restored.Lines,
                line => { Assert.Equal(first.Id, line.VariantId); Assert.Equal(2, line.Quantity); },
                line => { Assert.Equal(second.Id, line.VariantId); Assert.Equal(1, line.Quantity); });
        });
    }

    [Fact]
    public void Failed_recovered_sale_rolls_back_earlier_lines_and_keeps_recovery_checkpoint()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var first = LoadVariant(database, 1);
            var second = LoadVariant(database, 2);
            Execute(database, $"UPDATE variants SET stock_quantity=0 WHERE id={second.Id};");
            const string operationKey = "stage61-sales-recovery-failed-checkout";
            const string cacheKey = "sales-cart-user-failed-checkout";
            var cache = new RecoveryCacheService(database);
            var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(first.Id, 1),
                 new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(second.Id, 1)],
                0, operationKey, customerId, null);
            cache.Save(cacheKey, "sales-cart", payload);
            var beforeFirst = Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={first.Id};");

            Assert.Throws<InvalidOperationException>(() => new SalesService(database).CommitSale(
                [new CartLine { Variant = first }, new CartLine { Variant = second }],
                0,
                [new PaymentAllocation("نقدی", first.SalePriceToman + second.SalePriceToman, "cash")],
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(beforeFirst, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={first.Id};"));
            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            var retained = Assert.IsType<RecoverySnapshot>(cache.Get(cacheKey));
            var restoredPayload = Assert.IsType<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(cache.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(retained));
            Assert.Equal(payload.DiscountToman, restoredPayload.DiscountToman);
            Assert.Equal(payload.OperationKey, restoredPayload.OperationKey);
            Assert.Equal(payload.CustomerId, restoredPayload.CustomerId);
            Assert.Equal(payload.OpenCartId, restoredPayload.OpenCartId);
            Assert.Collection(restoredPayload.Lines,
                line => Assert.Equal(payload.Lines[0], line),
                line => Assert.Equal(payload.Lines[1], line));
        });
    }

    [Fact]
    public void Recovered_sale_can_retry_after_stock_is_restored_using_the_same_operation_key()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            const string operationKey = "stage61-sales-recovery-retry-same-key";
            const string cacheKey = "sales-cart-user-retry-same-key";
            var cache = new RecoveryCacheService(database);
            var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 1)], 0, operationKey, customerId, null);
            cache.Save(cacheKey, "sales-cart", payload);
            Execute(database, $"UPDATE variants SET stock_quantity=0 WHERE id={variant.Id};");
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            Assert.Throws<InvalidOperationException>(() => new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey, customerId, shiftId, "qa-stage61"));
            Assert.NotNull(cache.Get(cacheKey));

            Execute(database, $"UPDATE variants SET stock_quantity=1 WHERE id={variant.Id};");
            var sales = new SalesService(database);
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0, payments,
                TiyaPos.ViewModels.SalesViewModel.ResolveRecoveryOperationKey(payload.OperationKey),
                customerId, shiftId, "qa-stage61");
            var replay = sales.CommitSale([new CartLine { Variant = variant }], 0, payments,
                payload.OperationKey!, customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(invoice, sales.FindCommittedInvoiceByOperationKey(operationKey));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variant.Id};"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='{operationKey}');"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='{operationKey}');"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='{operationKey}');"));
        });
    }

    [Fact]
    public void Successful_recovered_sale_clears_only_its_matching_checkpoint_and_preserves_other_user_cart()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            const string operationKey = "stage61-sales-recovery-clear-own-checkpoint";
            const string cacheKey = "sales-cart-user-clear-own";
            const string otherKey = "sales-cart-user-other";
            var cache = new RecoveryCacheService(database);
            var payload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 1)], 0, operationKey, customerId, null);
            cache.Save(cacheKey, "sales-cart", payload);
            cache.Save(otherKey, "sales-cart", new { OperationKey = "other-user-operation", Value = 9 });

            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, customerId, shiftId, "qa-stage61");

            Assert.NotNull(new SalesService(database).FindCommittedInvoiceByOperationKey(payload.OperationKey));
            Assert.True(cache.ClearIfMatches(cacheKey, "sales-cart", payload));
            Assert.Null(cache.Get(cacheKey));
            Assert.NotNull(cache.Get(otherKey));
            Assert.Equal(invoice, ScalarText(database, $"SELECT invoice_number FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM recovery_cache;"));
        });
    }

    [Fact]
    public void Stale_sales_recovery_cleanup_cannot_remove_a_newer_operation_after_checkout_restart()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            const string cacheKey = "sales-cart-user-stale-cleanup";
            var cache = new RecoveryCacheService(database);
            var oldPayload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 1)], 0,
                "stage61-sales-old-operation", customerId, null);
            var newerPayload = new TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload(
                [new TiyaPos.ViewModels.SalesViewModel.RecoveryLine(variant.Id, 2)], 50,
                "stage61-sales-new-operation", customerId, "open-cart-new");
            cache.Save(cacheKey, "sales-cart", oldPayload);
            cache.Save(cacheKey, "sales-cart", newerPayload);

            Assert.False(cache.ClearIfMatches(cacheKey, "sales-cart", oldPayload));
            var retained = Assert.IsType<RecoverySnapshot>(cache.Get(cacheKey));
            var restored = Assert.IsType<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(
                cache.Deserialize<TiyaPos.ViewModels.SalesViewModel.SalesRecoveryPayload>(retained));
            Assert.Equal(newerPayload.OperationKey, restored.OperationKey);
            Assert.Equal(newerPayload.DiscountToman, restored.DiscountToman);
            Assert.Equal(newerPayload.OpenCartId, restored.OpenCartId);
            Assert.Equal(2, Assert.Single(restored.Lines).Quantity);
        });
    }

    [Fact]
    public void Customer_lookup_by_id_returns_active_record_and_excludes_deactivated_customers()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var customers = new CustomerService(database);
            var customer = customers.GetById(customerId);
            Assert.NotNull(customer);
            Assert.Equal(customerId, customer.Id);
            Assert.Equal("QA Stage61 Customer", customer.FullName);

            Execute(database, $"UPDATE customers SET is_active=0 WHERE id={customerId};");
            Assert.Null(customers.GetById(customerId));
            Assert.Null(customers.GetById(-1));
        });
    }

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
    public void Payment_method_management_requires_an_active_manager_at_service_layer()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var registry = new PaymentMethodService(database);
            var sellerSession = LoadSession(database, "qa-stage61");
            var managerSession = LoadSession(database, "qa-manager");
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.AddProviderCreditMethod("روش غیرمجاز", sellerSession));
            var forgedManagerClaim = sellerSession with { Role = "manager" };
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.AddProviderCreditMethod("نشست جعلی", forgedManagerClaim));
            var provider = registry.AddProviderCreditMethod("روش مدیریتی", managerSession);
            var originalOrder = registry.GetAll().Single(x => x.MethodId == provider.MethodId).SortOrder;

            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.Rename(provider.MethodId, "تغییر غیرمجاز", sellerSession));
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.SetActive(provider.MethodId, false, sellerSession));
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.Move(provider.MethodId, -1, sellerSession));

            var unchanged = registry.GetAll().Single(x => x.MethodId == provider.MethodId);
            Assert.Equal("روش مدیریتی", unchanged.Title);
            Assert.True(unchanged.IsActive);
            Assert.Equal(originalOrder, unchanged.SortOrder);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));

            registry.Rename(provider.MethodId, "عنوان مدیر", managerSession);
            registry.SetActive(provider.MethodId, false, managerSession);
            registry.SetActive(provider.MethodId, true, managerSession);
            var orderBeforeMove = registry.GetAll().Select(x => x.MethodId).ToArray();
            var providerIndexBeforeMove = Array.IndexOf(orderBeforeMove, provider.MethodId);
            Assert.True(providerIndexBeforeMove > 0);

            registry.Move(provider.MethodId, -1, managerSession);

            var orderAfterMove = registry.GetAll().Select(x => x.MethodId).ToArray();
            Assert.Equal(providerIndexBeforeMove - 1, Array.IndexOf(orderAfterMove, provider.MethodId));
            Assert.Equal(orderBeforeMove[providerIndexBeforeMove - 1], orderAfterMove[providerIndexBeforeMove]);
            Assert.Equal("عنوان مدیر", registry.GetAll().Single(x => x.MethodId == provider.MethodId).Title);
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager';");
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.AddProviderCreditMethod("مدیر تنزل‌یافته", managerSession));
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));

            Execute(database, "UPDATE app_users SET role='manager',is_active=0 WHERE username='qa-manager';");
            Assert.Throws<UnauthorizedAccessException>(() =>
                registry.Rename(provider.MethodId, "مدیر غیرفعال", managerSession));
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Payment_method_titles_are_trimmed_unique_and_length_validated_without_audit_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var first = registry.AddProviderCreditMethod("  Provider Alpha  ", manager);
            Assert.Equal("Provider Alpha", first.Title);
            var second = registry.AddProviderCreditMethod("Provider Beta", manager);
            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            Assert.Throws<InvalidOperationException>(() =>
                registry.AddProviderCreditMethod("provider alpha", manager));
            Assert.Throws<InvalidOperationException>(() =>
                registry.Rename(second.MethodId, " PROVIDER ALPHA ", manager));
            Assert.Throws<ArgumentException>(() =>
                registry.AddProviderCreditMethod("   ", manager));
            Assert.Throws<ArgumentException>(() =>
                registry.AddProviderCreditMethod("X", manager));
            Assert.Throws<ArgumentException>(() =>
                registry.Rename(second.MethodId, new string('A', 61), manager));

            Assert.Equal("Provider Alpha", registry.GetAll().Single(x => x.MethodId == first.MethodId).Title);
            Assert.Equal("Provider Beta", registry.GetAll().Single(x => x.MethodId == second.MethodId).Title);
            Assert.Equal(auditBefore, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Dynamic_provider_payment_methods_support_more_than_four_definitions_without_a_fixed_limit()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var titles = Enumerable.Range(1, 8).Select(index => "ارائه‌دهنده آزمایشی " + index).ToArray();

            var created = titles.Select(title => registry.AddProviderCreditMethod(title, manager)).ToArray();
            var providerMethods = registry.GetActive()
                .Where(method => method.MethodGroup == "provider_credit")
                .ToArray();

            Assert.Equal(8, created.Length);
            Assert.Equal(8, providerMethods.Length);
            Assert.Equal(8, providerMethods.Select(method => method.MethodId).Distinct().Count());
            Assert.Equal(titles, providerMethods.Select(method => method.Title).ToArray());
            Assert.All(providerMethods, method =>
            {
                Assert.StartsWith("provider-credit:", method.MethodId);
                Assert.True(method.IsActive);
                Assert.False(method.IsSystem);
            });
        });
    }

    [Fact]
    public void Dynamic_provider_payment_methods_preserve_manager_order_and_keep_deactivated_history()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var first = registry.AddProviderCreditMethod("ترتیب ارائه‌دهنده اول", manager);
            var second = registry.AddProviderCreditMethod("ترتیب ارائه‌دهنده دوم", manager);
            var third = registry.AddProviderCreditMethod("ترتیب ارائه‌دهنده سوم", manager);

            var beforeMove = registry.GetActive()
                .Where(method => method.MethodGroup == "provider_credit")
                .Select(method => method.MethodId)
                .ToArray();
            Assert.Equal(new[] { first.MethodId, second.MethodId, third.MethodId }, beforeMove);

            registry.Move(third.MethodId, -1, manager);
            var afterMove = registry.GetActive()
                .Where(method => method.MethodGroup == "provider_credit")
                .Select(method => method.MethodId)
                .ToArray();
            Assert.Equal(new[] { first.MethodId, third.MethodId, second.MethodId }, afterMove);

            registry.SetActive(third.MethodId, false, manager);
            var activeProviderIds = registry.GetActive()
                .Where(method => method.MethodGroup == "provider_credit")
                .Select(method => method.MethodId)
                .ToArray();
            var historical = Assert.Single(registry.GetAll(), method => method.MethodId == third.MethodId);

            Assert.Equal(new[] { first.MethodId, second.MethodId }, activeProviderIds);
            Assert.Equal("ترتیب ارائه‌دهنده سوم", historical.Title);
            Assert.Equal("provider_credit", historical.MethodGroup);
            Assert.False(historical.IsActive);
            Assert.Equal(third.MethodId, historical.MethodId);
        });
    }

    [Fact]
    public void Deactivating_unknown_payment_method_reports_not_found_even_when_only_one_method_is_active()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            Execute(database, "UPDATE payment_methods SET is_active=0 WHERE method_id<>'cash';");
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            var error = Assert.Throws<InvalidOperationException>(() =>
                registry.SetActive("missing-payment-method", false, manager));

            Assert.Equal("روش پرداخت پیدا نشد.", error.Message);
            Assert.True(registry.GetAll().Single(x => x.MethodId == "cash").IsActive);
            Assert.Equal(auditBefore, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Renaming_unknown_payment_method_reports_not_found_before_title_validation_without_audit_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            var duplicateTitle = Assert.Throws<InvalidOperationException>(() =>
                registry.Rename("missing-payment-method", "نقدی", manager));
            Assert.Equal("روش پرداخت پیدا نشد.", duplicateTitle.Message);

            var invalidTitle = Assert.Throws<InvalidOperationException>(() =>
                registry.Rename("missing-payment-method", "X", manager));
            Assert.Equal("روش پرداخت پیدا نشد.", invalidTitle.Message);

            Assert.Equal(auditBefore, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Fully_discounted_sale_commits_without_payment_allocations_and_replays_idempotently()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var operationKey = "stage61-zero-total-sale-001";
            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }],
                variant.SalePriceToman,
                Array.Empty<PaymentAllocation>(),
                operationKey,
                shiftId: shiftId,
                createdBy: "qa-stage61");

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-zero-total-sale-001' AND total_toman=0 AND received_toman=0 AND payment_method='';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-zero-total-sale-001');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-zero-total-sale-001');"));

            var replay = sales.CommitSale(
                [new CartLine { Variant = variant }],
                variant.SalePriceToman,
                Array.Empty<PaymentAllocation>(),
                operationKey,
                shiftId: shiftId,
                createdBy: "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-zero-total-sale-001';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-zero-total-sale-001');"));
        });
    }

    [Fact]
    public void Provider_credit_only_sale_needs_no_customer_and_replays_after_method_deactivation_and_shift_close()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("اعتباری مستقل آزمون", manager);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-provider-only-replay-001";
            var payments = new[]
            {
                new PaymentAllocation(provider.Title, variant.SalePriceToman, provider.MethodId)
            };

            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId: null, shiftId: shiftId, createdBy: "qa-stage61");

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-provider-only-replay-001' AND customer_id IS NULL;"));
            Assert.Equal(variant.SalePriceToman, Scalar(database, "SELECT received_toman FROM sales WHERE operation_key='stage61-provider-only-replay-001';"));
            Assert.Equal("ثبت_دستی_در_انتظار_تأیید_ارائه‌دهنده", ScalarText(database, "SELECT status FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-only-replay-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));

            methods.SetActive(provider.MethodId, false, manager);
            Execute(database, "UPDATE shift_sessions SET status='closed',closed_by='qa-stage61',closed_at=CURRENT_TIMESTAMP WHERE id=" + shiftId + ";");

            var replay = sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId: null, shiftId: shiftId, createdBy: "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-provider-only-replay-001';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-only-replay-001');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-only-replay-001');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Concurrent_retries_with_the_same_operation_key_commit_one_sale_and_return_one_invoice()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[]
            {
                new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")
            };
            const string operationKey = "stage61-concurrent-idempotency-001";
            using var start = new ManualResetEventSlim(false);

            Task<string> CommitConcurrently() => Task.Run(() =>
            {
                start.Wait();
                return sales.CommitSale(lines, 0, payments, operationKey,
                    customerId, shiftId, "qa-stage61");
            });

            var first = CommitConcurrently();
            var second = CommitConcurrently();
            start.Set();
            var invoices = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.Equal(invoices[0], invoices[1]);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-concurrent-idempotency-001';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-concurrent-idempotency-001');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-concurrent-idempotency-001');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-concurrent-idempotency-001');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-concurrent-idempotency-001');"));
            Assert.Equal((long)variant.StockQuantity - 1, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Concurrent_sale_and_provider_method_deactivation_never_commit_a_sale_using_an_inactive_method()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("اعتباری هم‌زمان آزمون", manager);
            var variant = LoadVariant(database, 1);
            var initialStock = (long)variant.StockQuantity;
            var sales = new SalesService(database);
            var payments = new[]
            {
                new PaymentAllocation(provider.Title, variant.SalePriceToman, provider.MethodId)
            };
            using var start = new ManualResetEventSlim(false);

            var saleTask = Task.Run(() =>
            {
                start.Wait();
                try
                {
                    return (Invoice: sales.CommitSale(
                        [new CartLine { Variant = variant }], 0, payments,
                        "stage61-sale-deactivate-race-001", customerId, shiftId, "qa-stage61"),
                        Error: (Exception?)null);
                }
                catch (Exception error)
                {
                    return (Invoice: (string?)null, Error: error);
                }
            });
            var deactivateTask = Task.Run(() =>
            {
                start.Wait();
                try
                {
                    methods.SetActive(provider.MethodId, false, manager);
                    return (Exception?)null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            start.Set();
            var saleResult = saleTask.GetAwaiter().GetResult();
            var deactivateError = deactivateTask.GetAwaiter().GetResult();

            Assert.Null(deactivateError);
            Assert.False(methods.GetAll().Single(x => x.MethodId == provider.MethodId).IsActive);

            var saleCount = Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-sale-deactivate-race-001';");
            if (saleResult.Invoice is not null)
            {
                Assert.Null(saleResult.Error);
                Assert.Equal(1L, saleCount);
                Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-sale-deactivate-race-001') AND method_id='" + provider.MethodId + "';"));
                Assert.Equal(initialStock - 1, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
                Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-sale-deactivate-race-001');"));
                Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-sale-deactivate-race-001');"));
            }
            else
            {
                Assert.IsType<InvalidOperationException>(saleResult.Error);
                Assert.Contains("غیرفعال", saleResult.Error!.Message);
                Assert.Equal(0L, saleCount);
                Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE method_id='" + provider.MethodId + "';"));
                Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
                Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale';"));
                Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            }
        });
    }

    [Fact]
    public void Customer_financial_operations_reject_revoked_or_forged_manager_sessions_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var service = new CustomerService(database);
            var manager = LoadSession(database, "qa-manager");
            var seller = LoadSession(database, "qa-stage61");
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddDeposit(customerId, 1000, "unauthorized", "customer-auth-seller-001", seller));
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddDeposit(customerId, 1000, "forged", "customer-auth-forged-001", seller with { Role = "manager" }));

            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager';");
            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddDeposit(customerId, 1000, "revoked", "customer-auth-revoked-001", manager));

            Assert.Equal(0L, Scalar(database, "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_operations;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer';"));
        });
    }

    [Fact]
    public void Customer_financial_operations_reject_invalid_inputs_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-customer-invalid-input-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, 1, "روش نامعتبر", null, "stage61-invalid-method", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, 0, "نقدی", null, "stage61-invalid-zero-payment", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, variant.SalePriceToman + 1, "نقدی", null, "stage61-invalid-overpayment", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 0, null, "stage61-invalid-zero-deposit", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 1, null, " ", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 1, new string('x', 501), "stage61-invalid-long-note", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId + 9999, 1, null, "stage61-invalid-customer", manager));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_operations;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer';"));
        });
    }

    [Fact]
    public void Customer_deposit_overflow_is_rejected_without_partial_ledger_or_audit_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            Execute(database, "UPDATE customers SET deposit_balance_toman=9223372036854775807 WHERE id=" + customerId + ";");

            var service = new CustomerService(database);
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 1, "افزایش بیش از ظرفیت", "stage61-deposit-overflow", manager));

            Assert.Equal(9223372036854775807L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_operations;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer';"));
        });
    }

    [Fact]
    public void Customer_debt_payment_replay_is_idempotent_and_rejects_reused_key_with_different_context()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-customer-ledger-replay-sale", customerId, shiftId, "qa-stage61");
            var service = new CustomerService(database);
            const string operationKey = "stage61-customer-ledger-payment-001";

            service.ReceiveDebtPayment(customerId, variant.SalePriceToman / 2, "نقدی", "پرداخت اول", operationKey, manager);
            service.ReceiveDebtPayment(customerId, variant.SalePriceToman / 2, "نقدی", "پرداخت اول", operationKey, manager);

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, variant.SalePriceToman / 2, "کارتخوان", "پرداخت متفاوت", operationKey, manager));

            var remaining = variant.SalePriceToman - variant.SalePriceToman / 2;
            Assert.Equal(remaining, Scalar(database, "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM customer_operations WHERE operation_key='" + operationKey + "';"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='customer.payment';"));
            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-customer-ledger-replay-sale';"));
        });
    }

    [Fact]
    public void Customer_deposit_and_application_replays_reject_changed_context_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-deposit-idempotency-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            service.AddDeposit(customerId, 1000, "بیعانه ثابت", "stage61-deposit-idempotency-add", manager);
            service.AddDeposit(customerId, 1000, "بیعانه ثابت", "stage61-deposit-idempotency-add", manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 1001, "بیعانه ثابت", "stage61-deposit-idempotency-add", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 1000, "توضیح متفاوت", "stage61-deposit-idempotency-add", manager));

            service.ApplyDepositToDebt(customerId, 400, "stage61-deposit-idempotency-apply", manager);
            service.ApplyDepositToDebt(customerId, 400, "stage61-deposit-idempotency-apply", manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.ApplyDepositToDebt(customerId, 401, "stage61-deposit-idempotency-apply", manager));

            Assert.Equal(600L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(variant.SalePriceToman - 400, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(2L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit_used';"));
            Assert.Equal(2L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action IN ('customer.deposit','customer.deposit_apply');"));
        });
    }

    [Fact]
    public void Customer_deposit_application_and_partial_then_full_debt_settlement_reconcile_without_overdraw()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 4);

            var sales = new SalesService(database);
            sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-deposit-settlement-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            var deposit = variant.SalePriceToman / 2;
            var applied = deposit / 2;
            service.AddDeposit(customerId, deposit, "بیعانه آزمون", "stage61-deposit-add", manager);
            service.AddDeposit(customerId, deposit, "بیعانه آزمون", "stage61-deposit-add", manager);
            service.ApplyDepositToDebt(customerId, applied, "stage61-deposit-apply", manager);
            service.ApplyDepositToDebt(customerId, applied, "stage61-deposit-apply", manager);

            var remainingDebt = variant.SalePriceToman - applied;
            var remainingDeposit = deposit - applied;
            Assert.Equal(remainingDeposit, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(remainingDebt, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));

            Assert.Throws<InvalidOperationException>(() =>
                service.ApplyDepositToDebt(customerId, remainingDeposit + 1, "stage61-deposit-overdraw", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, remainingDebt + 1, "نقدی", "پرداخت بیش از بدهی", "stage61-debt-overpay", manager));

            var partialPayment = remainingDebt / 2;
            service.ReceiveDebtPayment(customerId, partialPayment, "نقدی", "تسویه جزئی", "stage61-debt-partial", manager);
            var finalPayment = remainingDebt - partialPayment;
            service.ReceiveDebtPayment(customerId, finalPayment, "کارتخوان", "تسویه کامل", "stage61-debt-final", manager);

            Assert.Equal(0L, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(remainingDeposit, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(4L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit_used';"));
            Assert.Equal(3L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit_apply';"));
        });
    }

    [Fact]
    public void Store_credit_sales_without_an_active_customer_roll_back_every_persisted_change()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var payment = new[]
            {
                new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")
            };
            var initialStock = (long)variant.StockQuantity;
            var initialAuditCount = Scalar(database, "SELECT COUNT(*) FROM audit_log;");

            var missingCustomer = Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payment,
                "stage61-store-credit-missing-customer", shiftId: shiftId, createdBy: "qa-stage61"));
            Assert.Contains("مشتری", missingCustomer.Message);

            Execute(database, "UPDATE customers SET is_active=0 WHERE id=" + customerId + ";");
            var inactiveCustomer = Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payment,
                "stage61-store-credit-inactive-customer", customerId, shiftId, "qa-stage61"));
            Assert.Contains("مشتری", inactiveCustomer.Message);

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key IN ('stage61-store-credit-missing-customer','stage61-store-credit-inactive-customer');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id IN (SELECT id FROM sales WHERE operation_key IN ('stage61-store-credit-missing-customer','stage61-store-credit-inactive-customer'));"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='debt';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale';"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(initialAuditCount, Scalar(database, "SELECT COUNT(*) FROM audit_log;"));
        });
    }

    [Fact]
    public void Mixed_provider_and_store_credit_payment_is_idempotent_and_keeps_ledgers_separate()
    {
        WithDatabase(database =>
        {
            var (userId, customerId, shiftId) = CreateContext(database);
            var managerSession = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("دیجی‌پی آزمون", managerSession);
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

    [Theory]
    [InlineData("payment")]
    [InlineData("customer")]
    [InlineData("shift")]
    [InlineData("actor")]
    public void Reusing_operation_key_with_changed_sale_context_is_rejected_without_side_effects(string changedField)
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-idempotency-context-001";
            var originalInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }],
                0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey,
                customerId,
                shiftId,
                "qa-stage61");

            var replayCustomerId = customerId;
            var replayShiftId = shiftId;
            var replayActor = "qa-stage61";
            IReadOnlyList<PaymentAllocation> replayPayments =
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")];

            if (changedField == "payment")
                replayPayments = [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")];
            else if (changedField == "customer")
            {
                using var db = database.OpenConnection();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO customers(mobile,full_name) VALUES('09000000062','مشتری دوم آزمون'); SELECT last_insert_rowid();";
                replayCustomerId = Convert.ToInt64(cmd.ExecuteScalar());
            }
            else if (changedField == "shift")
            {
                using var db = database.OpenConnection();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,status,closed_by,closed_at) SELECT user_id,'qa-stage61',0,'closed','qa-stage61',CURRENT_TIMESTAMP FROM shift_sessions WHERE id=$shift; SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("$shift", shiftId);
                replayShiftId = Convert.ToInt64(cmd.ExecuteScalar());
            }
            else if (changedField == "actor")
                replayActor = "different-seller";

            var error = Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }],
                0,
                replayPayments,
                operationKey,
                replayCustomerId,
                replayShiftId,
                replayActor));
            Assert.Contains("اطلاعات متفاوت", error.Message, StringComparison.Ordinal);

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-idempotency-context-001';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-idempotency-context-001');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-idempotency-context-001');"));
            Assert.Equal(originalInvoice, Convert.ToString(ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-idempotency-context-001';")));
        });
    }

    [Fact]
    public void Mixed_cash_card_store_credit_and_multiple_provider_methods_keep_payment_groups_separate()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var managerSession = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var firstProvider = registry.AddProviderCreditMethod("دیجی‌پی ترکیبی", managerSession);
            var secondProvider = registry.AddProviderCreditMethod("اسنپ‌پی ترکیبی", managerSession);
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 10);

            const long storeCredit = 3;
            const long firstProviderAmount = 1;
            const long secondProviderAmount = 2;
            const long cardAmount = 4;
            var cashAmount = variant.SalePriceToman - storeCredit - firstProviderAmount
                - secondProviderAmount - cardAmount;
            var payments = new[]
            {
                new PaymentAllocation("نقدی", cashAmount, "cash"),
                new PaymentAllocation("کارت", cardAmount, "card"),
                new PaymentAllocation("نسیه", storeCredit, "store_credit"),
                new PaymentAllocation(firstProvider.Title, firstProviderAmount, firstProvider.MethodId),
                new PaymentAllocation(secondProvider.Title, secondProviderAmount, secondProvider.MethodId)
            };

            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                "stage61-all-payment-groups-001", customerId, shiftId, "qa-stage61");

            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice);";
            cmd.Parameters.AddWithValue("$invoice", invoice);
            Assert.Equal(5L, Convert.ToInt64(cmd.ExecuteScalar()));

            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT amount_toman FROM customer_ledger WHERE customer_id=$customer AND entry_type='debt';";
            cmd.Parameters.AddWithValue("$customer", customerId);
            Assert.Equal(storeCredit, Convert.ToInt64(cmd.ExecuteScalar()));

            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT received_toman FROM sales WHERE invoice_number=$invoice;";
            cmd.Parameters.AddWithValue("$invoice", invoice);
            Assert.Equal(variant.SalePriceToman - storeCredit, Convert.ToInt64(cmd.ExecuteScalar()));

            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT status FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice) AND method_id=$method;";
            cmd.Parameters.AddWithValue("$invoice", invoice);
            cmd.Parameters.AddWithValue("$method", "card");
            Assert.Equal("ثبت_دستی_بدون_تأیید_دستگاه", Convert.ToString(cmd.ExecuteScalar()));

            foreach (var provider in new[] { firstProvider, secondProvider })
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$invoice", invoice);
                cmd.Parameters.AddWithValue("$method", provider.MethodId);
                Assert.Equal("ثبت_دستی_در_انتظار_تأیید_ارائه‌دهنده", Convert.ToString(cmd.ExecuteScalar()));
            }
        });
    }

    [Fact]
    public void Sales_commit_rejects_line_and_payment_overflow_before_persistence()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            Execute(database, "UPDATE variants SET sale_price_toman=9223372036854775807 WHERE id=1;");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }, new CartLine { Variant = variant }],
                0,
                [new PaymentAllocation("نقدی", 0, "cash")],
                "stage61-line-total-overflow",
                shiftId: shiftId,
                createdBy: "qa-stage61"));

            var manager = LoadSession(database, "qa-manager");
            var provider = new PaymentMethodService(database).AddProviderCreditMethod("درگاه آزمون سرریز", manager);
            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }],
                0,
                [
                    new PaymentAllocation("نقدی", long.MaxValue, "cash"),
                    new PaymentAllocation(provider.Title, 1, provider.MethodId)
                ],
                "stage61-payment-total-overflow",
                shiftId: shiftId,
                createdBy: "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key IN ('stage61-line-total-overflow','stage61-payment-total-overflow');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id IN (SELECT id FROM sales WHERE operation_key IN ('stage61-line-total-overflow','stage61-payment-total-overflow'));"));
        });
    }

    [Fact]
    public void Financial_reports_reject_integer_aggregate_overflow_with_actionable_errors()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            Execute(database, """
                INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman)
                VALUES
                  ('report-overflow-a','RPT-OVERFLOW-A',9223372036854775807,0,9223372036854775807,'نقدی',9223372036854775807),
                  ('report-overflow-b','RPT-OVERFLOW-B',1,0,1,'نقدی',1);
                INSERT INTO sale_payments(sale_id,method_id,method,amount_toman,status)
                SELECT id,'cash','نقدی',subtotal_toman,'ثبت_شده'
                FROM sales WHERE operation_key IN ('report-overflow-a','report-overflow-b');
                """);

            var manager = LoadSession(database, "qa-manager");
            var reports = new ReportsService(database);
            var from = DateOnly.FromDateTime(DateTime.UtcNow);
            var to = from;

            var summaryError = Assert.Throws<InvalidOperationException>(() =>
                reports.GetSummary(from, to, manager));
            Assert.Contains("محدوده عددی", summaryError.Message, StringComparison.Ordinal);

            var paymentError = Assert.Throws<InvalidOperationException>(() =>
                reports.GetPaymentBreakdown(from, to, manager));
            Assert.Contains("محدوده عددی", paymentError.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Financial_summary_rejects_cost_and_inventory_multiplication_overflow()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            Execute(database, "UPDATE variants SET purchase_price_toman=9223372036854775807,stock_quantity=2 WHERE id=1;");
            var inventoryError = Assert.Throws<InvalidOperationException>(() =>
                reports.GetSummary(today, today, manager));
            Assert.Contains("بهای تمام‌شده یا ارزش موجودی", inventoryError.Message, StringComparison.Ordinal);

            Execute(database, """
                UPDATE variants SET stock_quantity=0 WHERE id=1;
                INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,payment_method,received_toman)
                VALUES ('report-cost-product-overflow','RPT-COST-PRODUCT-OVERFLOW',2,0,2,'نقدی',2);
                INSERT INTO sale_lines(sale_id,variant_id,product_name_snapshot,barcode_snapshot,size_snapshot,color_snapshot,quantity,unit_price_toman,line_total_toman)
                SELECT id,1,'آیتم آزمون','QA-COST-OVERFLOW',NULL,NULL,2,1,2
                FROM sales WHERE operation_key='report-cost-product-overflow';
                """);

            var costError = Assert.Throws<InvalidOperationException>(() =>
                reports.GetSummary(today, today, manager));
            Assert.Contains("بهای تمام‌شده یا ارزش موجودی", costError.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Sales_amount_aggregation_rejects_overflow_and_accepts_valid_totals()
    {
        Assert.False(SalesService.TrySumAmounts(new[] { long.MaxValue, 1L }, out var total));
        Assert.Equal(0L, total);
        Assert.True(SalesService.TrySumAmounts(new[] { 120L, 80L, 50L }, out total));
        Assert.Equal(250L, total);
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
    public void Mid_sale_stock_failure_rolls_back_prior_stock_decrement_and_all_financial_records()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var firstVariant = LoadVariant(database, 1);
            var secondVariant = LoadVariant(database, 2);
            Assert.True(firstVariant.StockQuantity > 0);
            Assert.True(firstVariant.SalePriceToman + secondVariant.SalePriceToman > 1);

            Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=2;");
            var firstStockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            var total = checked(firstVariant.SalePriceToman + secondVariant.SalePriceToman);
            var storeCredit = 1L;
            var sales = new SalesService(database);

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [
                    new CartLine { Variant = firstVariant },
                    new CartLine { Variant = secondVariant }
                ],
                0,
                [
                    new PaymentAllocation("نقدی", total - storeCredit, "cash"),
                    new PaymentAllocation("نسیه", storeCredit, "store_credit")
                ],
                "stage61-mid-sale-rollback-001",
                customerId,
                shiftId,
                "qa-stage61"));

            Assert.Equal(firstStockBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-mid-sale-rollback-001';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id IN (SELECT id FROM sales WHERE operation_key='stage61-mid-sale-rollback-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='debt';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale' AND variant_id IN (1,2);"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND actor='qa-stage61';"));
        });
    }

    [Fact]
    public void Disabled_provider_method_is_rejected_for_new_sales_without_persistence()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var managerSession = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("اسنپ‌پی آزمون", managerSession);
            var staleResolvedPayment = new List<(PaymentAllocation Payment, PaymentMethod Definition)>
            {
                (new PaymentAllocation(provider.Title, 1, provider.MethodId), provider)
            };
            registry.SetActive(provider.MethodId, false, managerSession);

            // Simulate a method resolved as active before the manager deactivated it.
            using (var db = database.OpenConnection())
            using (var tx = db.BeginTransaction())
            {
                Assert.Throws<InvalidOperationException>(() =>
                    SalesService.EnsurePaymentMethodsActive(db, tx, staleResolvedPayment));
                tx.Rollback();
            }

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

    [Fact]
    public void Reports_run_on_fresh_database_and_group_provider_credit_by_stable_method_identity()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var managerSession = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var first = registry.AddProviderCreditMethod("دیجی‌پی گزارش", managerSession);
            var second = registry.AddProviderCreditMethod("اسنپ‌پی گزارش", managerSession);
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 4);
            const long storeCredit = 1;
            var allocations = new[]
            {
                new PaymentAllocation("نقدی", variant.SalePriceToman - 4, "cash"),
                new PaymentAllocation("نسیه", storeCredit, "store_credit"),
                new PaymentAllocation(first.Title, 1, first.MethodId),
                new PaymentAllocation(second.Title, 2, second.MethodId)
            };
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0, allocations,
                "stage61-report-provider-breakdown", customerId, shiftId, "qa-stage61");
            registry.Rename(first.MethodId, "دیجی‌پی با عنوان جدید", managerSession);

            var actor = managerSession;
            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var summary = reports.GetSummary(today, today, actor);
            Assert.Equal(3L, summary.ProviderCredit);
            Assert.Equal(storeCredit, summary.Credit);
            Assert.Equal(variant.SalePriceToman - 4, summary.Cash);
            Assert.Equal(storeCredit, Scalar(database, "SELECT SUM(amount_toman) FROM customer_ledger WHERE entry_type='debt';"));
            Assert.Equal(1L, reports.GetTopProducts(today, today, actor).Single().Quantity);

            var breakdown = reports.GetPaymentBreakdown(today, today, actor);
            Assert.Contains(breakdown, x => x.MethodId == first.MethodId && x.MethodGroup == "provider_credit"
                && x.Title == first.Title && x.Amount == 1);
            Assert.Contains(breakdown, x => x.MethodId == second.MethodId && x.MethodGroup == "provider_credit"
                && x.Title == second.Title && x.Amount == 2);
            Assert.Contains(breakdown, x => x.MethodId == "store_credit" && x.MethodGroup == "store_credit"
                && x.Title == "نسیه" && x.Amount == storeCredit);
        });
    }

    [Fact]
    public void All_financial_reports_and_expense_operations_require_a_persisted_active_manager()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            void AssertDenied(UserSession session)
            {
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetSummary(today, today, session));
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetTopProducts(today, today, session));
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetPaymentBreakdown(today, today, session));
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetLowStock(session));
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetExpenses(today, today, session));
                Assert.Throws<UnauthorizedAccessException>(() => reports.AddExpense(session, "امنیت", 1, "نقدی", "نباید ثبت شود"));
            }

            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });

            Assert.NotNull(reports.GetSummary(today, today, manager));
            Assert.NotNull(reports.GetTopProducts(today, today, manager));
            Assert.NotNull(reports.GetPaymentBreakdown(today, today, manager));
            Assert.NotNull(reports.GetLowStock(manager));
            Assert.NotNull(reports.GetExpenses(today, today, manager));
            reports.AddExpense(manager, "آزمون امنیت", 25, "نقدی", "ثبت مجاز مدیر");
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM expenses WHERE category='آزمون امنیت';"));

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM expenses WHERE category='آزمون امنیت';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='expense.created';"));
        });
    }

    [Fact]
    public void Inventory_sensitive_reads_require_a_persisted_active_manager_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var managerInventory = new InventoryService(database, manager);
            var supplierId = managerInventory.AddSupplier("Stage61 security supplier", null, null);
            managerInventory.ReceivePurchase(supplierId, "SEC-001",
                [new PurchaseLineInput(1, 2, 123)], "security test setup", "stage61-inventory-security-setup");

            var sellerInventory = new InventoryService(database, seller);
            void AssertDenied(UserSession session)
            {
                var service = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => service.Search());
                Assert.Throws<UnauthorizedAccessException>(() => service.Suppliers());
                Assert.Throws<UnauthorizedAccessException>(() => service.SupplierBalance(supplierId));
            }

            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log;");
            var ledgerBefore = Scalar(database, "SELECT COUNT(*) FROM supplier_ledger;");
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });

            var inventory = Assert.Single(managerInventory.Search(), x => x.VariantId == 1);
            Assert.Equal(123L, inventory.PurchasePrice);
            Assert.Contains(managerInventory.Suppliers(), x => x.Id == supplierId);
            Assert.Equal(246L, managerInventory.SupplierBalance(supplierId));

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(auditBefore, Scalar(database, "SELECT COUNT(*) FROM audit_log;"));
            Assert.Equal(ledgerBefore, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger;"));
            Assert.Equal(stockBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }


    [Fact]
    public void Inventory_product_and_supplier_creation_require_persisted_active_manager_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");

            void AssertDenied(UserSession session)
            {
                var inventory = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => inventory.AddSupplier("Unauthorized supplier", null, null));
                Assert.Throws<UnauthorizedAccessException>(() => inventory.AddProduct(
                    "Unauthorized product", null, "STAGE61-UNAUTH-PRODUCT", null, null, 100, 50, 1, 0));
            }

            long[] Snapshot() =>
            [
                Scalar(database, "SELECT COUNT(*) FROM suppliers;"),
                Scalar(database, "SELECT COUNT(*) FROM products;"),
                Scalar(database, "SELECT COUNT(*) FROM variants;"),
                Scalar(database, "SELECT COUNT(*) FROM stock_movements;"),
                Scalar(database, "SELECT COUNT(*) FROM audit_log;")
            ];

            var before = Snapshot();
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(before, Snapshot());
        });
    }

    [Fact]
    public void Purchase_receipt_and_manual_stock_adjustment_require_manager_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var managerInventory = new InventoryService(database, manager);
            var supplierId = managerInventory.AddSupplier("Stage61 purchase authorization supplier", null, null);

            void AssertDenied(UserSession session)
            {
                var inventory = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => inventory.ReceivePurchase(
                    supplierId, "UNAUTH-RECEIPT", [new PurchaseLineInput(1, 1, 123)],
                    "unauthorized receipt", "stage61-unauthorized-receipt"));
                Assert.Throws<UnauthorizedAccessException>(() => inventory.AdjustStock(
                    1, 1, "unauthorized stock adjustment", "stage61-unauthorized-adjustment"));
            }

            long[] Snapshot() =>
            [
                Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"),
                Scalar(database, "SELECT COUNT(*) FROM purchase_receipts;"),
                Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines;"),
                Scalar(database, "SELECT COUNT(*) FROM supplier_ledger;"),
                Scalar(database, "SELECT COUNT(*) FROM stock_adjustments;"),
                Scalar(database, "SELECT COUNT(*) FROM stock_movements;"),
                Scalar(database, "SELECT COUNT(*) FROM audit_log;")
            ];

            var before = Snapshot();
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(before, Snapshot());
        });
    }

    [Fact]
    public void Supplier_cash_check_and_split_payments_require_manager_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var managerInventory = new InventoryService(database, manager);
            var supplierId = managerInventory.AddSupplier("Stage61 payment authorization supplier", null, null);
            managerInventory.ReceivePurchase(supplierId, "PAY-AUTH-SETUP",
                [new PurchaseLineInput(1, 2, 123)], "payment authorization setup", "stage61-payment-setup");

            void AssertDenied(UserSession session)
            {
                var inventory = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => inventory.RecordSupplierPayment(
                    supplierId, 50, "نقدی", null, null, null, "unauthorized cash payment",
                    "stage61-unauthorized-cash-payment"));
                Assert.Throws<UnauthorizedAccessException>(() => inventory.RecordSupplierPayment(
                    supplierId, 50, "چک", "CHK-UNAUTH-61", "2027-01-15", null,
                    "unauthorized check payment", "stage61-unauthorized-check-payment"));
                Assert.Throws<UnauthorizedAccessException>(() => inventory.RecordSupplierPaymentSplit(
                    supplierId, 100, 50, "CHK-SPLIT-UNAUTH-61", "2027-01-15", null,
                    "unauthorized split payment", "stage61-unauthorized-split-payment"));
            }

            long[] Snapshot() =>
            [
                Scalar(database, "SELECT COUNT(*) FROM supplier_payments;"),
                Scalar(database, "SELECT COUNT(*) FROM supplier_payment_batches;"),
                Scalar(database, "SELECT COUNT(*) FROM supplier_ledger;"),
                Scalar(database, "SELECT COUNT(*) FROM audit_log;"),
                Scalar(database, "SELECT COALESCE(SUM(CASE WHEN entry_type='purchase' THEN amount_toman ELSE -amount_toman END),0) FROM supplier_ledger WHERE supplier_id=" + supplierId + ";")
            ];

            var before = Snapshot();
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(before, Snapshot());
        });
    }

    [Fact]
    public void Stocktake_requires_persisted_active_manager_without_stock_or_ledger_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");

            void AssertDenied(UserSession session)
            {
                var inventory = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => inventory.RecordStocktake(
                    1, 7, "unauthorized stocktake", "stage61-unauthorized-stocktake"));
            }

            long[] Snapshot() =>
            [
                Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"),
                Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions;"),
                Scalar(database, "SELECT COUNT(*) FROM stocktake_lines;"),
                Scalar(database, "SELECT COUNT(*) FROM stock_movements;"),
                Scalar(database, "SELECT COUNT(*) FROM audit_log;")
            ];

            var before = Snapshot();
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(before, Snapshot());
        });
    }

    [Fact]
    public void Defective_transfer_and_disposal_require_manager_without_inventory_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var managerInventory = new InventoryService(database, manager);
            managerInventory.MoveToDefective(1, 1, "manager setup defective stock");

            void AssertDenied(UserSession session)
            {
                var inventory = new InventoryService(database, session);
                Assert.Throws<UnauthorizedAccessException>(() => inventory.MoveToDefective(
                    1, 1, "unauthorized defective transfer"));
                Assert.Throws<UnauthorizedAccessException>(() => inventory.DisposeDefective(
                    1, 1, "unauthorized defective disposal"));
            }

            long[] Snapshot() =>
            [
                Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"),
                Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1;"),
                Scalar(database, "SELECT COUNT(*) FROM defective_movements;"),
                Scalar(database, "SELECT COUNT(*) FROM stock_movements;"),
                Scalar(database, "SELECT COUNT(*) FROM audit_log;")
            ];

            var before = Snapshot();
            AssertDenied(seller);
            AssertDenied(seller with { Role = "manager" });
            AssertDenied(manager with { UserId = manager.UserId + 1000 });
            AssertDenied(manager with { Username = "forged-manager" });
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            AssertDenied(manager);
            Assert.Equal(before, Snapshot());
        });
    }

    [Fact]
    public void Unauthorized_low_stock_report_checks_manager_before_loading_store_settings()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            Execute(database, """
                INSERT INTO store_settings(settings_key,settings_json,revision,updated_by,updated_at)
                VALUES('store','not-json',1,'qa-stage61',CURRENT_TIMESTAMP)
                ON CONFLICT(settings_key) DO UPDATE SET settings_json='not-json',revision=revision+1;
                """);

            var seller = LoadSession(database, "qa-stage61");
            Assert.Throws<UnauthorizedAccessException>(() => new ReportsService(database).GetLowStock(seller));
        });
    }

    [Fact]
    public void Legacy_return_tables_are_backed_up_then_removed_in_dependency_order()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tiya-stage61-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "legacy.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var legacy = new SqliteConnection(connectionString))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """"
                    CREATE TABLE sales_returns(id INTEGER PRIMARY KEY);
                    CREATE TABLE "archive ""notes""" (id INTEGER PRIMARY KEY);
                    CREATE TABLE sales_return_lines(id INTEGER PRIMARY KEY, return_id INTEGER NOT NULL REFERENCES sales_returns(id));
                    CREATE TABLE sales_exchange_lines(id INTEGER PRIMARY KEY, return_line_id INTEGER REFERENCES sales_return_lines(id));
                    CREATE TABLE return_settlements(id INTEGER PRIMARY KEY, return_id INTEGER REFERENCES sales_returns(id));
                    INSERT INTO sales_returns(id) VALUES(1);
                    INSERT INTO sales_return_lines(id,return_id) VALUES(1,1);
                    INSERT INTO sales_exchange_lines(id,return_line_id) VALUES(1,1);
                    INSERT INTO return_settlements(id,return_id) VALUES(1,1);
                    """";
                cmd.ExecuteNonQuery();
            }

            var database = new PosDatabase();
            database.Initialize();
            using (var db = database.OpenConnection())
            using (var cmd = db.CreateCommand())
            {
                foreach (var removed in new[] { "sales_returns", "sales_return_lines", "sales_exchange_lines", "return_settlements" })
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$name", removed);
                    Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
                }
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
                cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$name", "archive \"notes\"");
                Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
                cmd.CommandText = "PRAGMA integrity_check";
                Assert.Equal("ok", Convert.ToString(cmd.ExecuteScalar()));
                cmd.CommandText = "PRAGMA foreign_key_check";
                using var fk = cmd.ExecuteReader();
                Assert.False(fk.Read());
            }

            var backupDirectory = Path.Combine(root, "Backups");
            var backups = Directory.GetFiles(backupDirectory, "TIYA_PRE_REMOVE_RETURNS_*.db");
            Assert.Single(backups);
            using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backups[0], Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            snapshot.Open();
            using var snapshotCheck = snapshot.CreateCommand();
            snapshotCheck.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('sales_returns','sales_return_lines','sales_exchange_lines','return_settlements')";
            Assert.Equal(4L, Convert.ToInt64(snapshotCheck.ExecuteScalar()));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Legacy_return_migration_fails_closed_when_an_external_table_references_removed_schema()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tiya-stage61-legacy-fk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "legacy.db");
        var previous = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
        try
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", path);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var legacy = new SqliteConnection(connectionString))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE sales_returns(id INTEGER PRIMARY KEY);
                    CREATE TABLE legacy_custom_dependency(id INTEGER PRIMARY KEY, return_id INTEGER REFERENCES sales_returns(id));
                    INSERT INTO sales_returns(id) VALUES(1);
                    INSERT INTO legacy_custom_dependency(id,return_id) VALUES(1,1);
                    """;
                cmd.ExecuteNonQuery();
            }

            var database = new PosDatabase();
            var error = Assert.Throws<InvalidOperationException>(() => database.Initialize());
            Assert.Contains("legacy_custom_dependency", error.Message, StringComparison.Ordinal);
            using var db = database.OpenConnection();
            using var check = db.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sales_returns'";
            Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
            check.CommandText = "SELECT COUNT(*) FROM legacy_custom_dependency";
            Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
            Assert.False(Directory.Exists(Path.Combine(root, "Backups")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TIYA_DB_PATH", previous);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Concurrent_customer_deposit_retries_with_same_operation_key_commit_once()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            const string operationKey = "stage61-concurrent-customer-deposit-001";
            using var start = new ManualResetEventSlim(false);

            Task<Exception?> AddDepositConcurrently() => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.AddDeposit(customerId, 750, "پرداخت هم‌زمان", operationKey, manager);
                    return null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            var first = AddDepositConcurrently();
            var second = AddDepositConcurrently();
            start.Set();
            var errors = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.All(errors, Assert.Null);
            Assert.Equal(750L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-concurrent-customer-deposit-001';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }


    [Fact]
    public void Concurrent_customer_debt_payment_retries_with_same_operation_key_commit_once()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 1);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-concurrent-debt-payment-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            var paymentAmount = variant.SalePriceToman / 2;
            const string operationKey = "stage61-concurrent-debt-payment-001";
            using var start = new ManualResetEventSlim(false);

            Task<Exception?> ReceivePaymentConcurrently() => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.ReceiveDebtPayment(customerId, paymentAmount, "نقدی",
                        "دریافت هم‌زمان", operationKey, manager);
                    return null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            var first = ReceivePaymentConcurrently();
            var second = ReceivePaymentConcurrently();
            start.Set();
            var errors = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.All(errors, Assert.Null);
            Assert.Equal(variant.SalePriceToman - paymentAmount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-concurrent-debt-payment-001' AND operation_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.payment';"));
        });
    }

    [Fact]
    public void Concurrent_customer_deposit_applications_with_same_operation_key_reduce_debt_once()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 1);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-concurrent-deposit-apply-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            const long depositAmount = 1000;
            const long applyAmount = 400;
            const string operationKey = "stage61-concurrent-deposit-apply-001";
            service.AddDeposit(customerId, depositAmount, "بیعانه برای اعمال هم‌زمان",
                "stage61-concurrent-deposit-apply-fund", manager);

            using var start = new ManualResetEventSlim(false);
            Task<Exception?> ApplyConcurrently() => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.ApplyDepositToDebt(customerId, applyAmount, operationKey, manager);
                    return null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            var first = ApplyConcurrently();
            var second = ApplyConcurrently();
            start.Set();
            var errors = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.All(errors, Assert.Null);
            Assert.Equal(depositAmount - applyAmount, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(variant.SalePriceToman - applyAmount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-concurrent-deposit-apply-001';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit_used';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit_apply';"));
            Assert.Equal(2L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
        });
    }


    [Fact]
    public void Concurrent_customer_deposit_applications_with_distinct_keys_cannot_overdraw_deposit()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 4);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-concurrent-distinct-deposit-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            var applyAmount = variant.SalePriceToman / 3;
            var depositAmount = applyAmount + applyAmount / 2;
            service.AddDeposit(customerId, depositAmount, "بیعانه محدود برای رقابت هم‌زمان",
                "stage61-concurrent-distinct-deposit-fund", manager);

            using var start = new ManualResetEventSlim(false);
            Task<Exception?> ApplyConcurrently(string operationKey) => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.ApplyDepositToDebt(customerId, applyAmount, operationKey, manager);
                    return null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            var first = ApplyConcurrently("stage61-concurrent-distinct-apply-001");
            var second = ApplyConcurrently("stage61-concurrent-distinct-apply-002");
            start.Set();
            var errors = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.Single(errors, error => error is null);
            var rejected = Assert.IsType<InvalidOperationException>(
                Assert.Single(errors, error => error is not null));
            Assert.Contains("بیعانه کافی", rejected.Message, StringComparison.Ordinal);

            Assert.Equal(depositAmount - applyAmount, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(variant.SalePriceToman - applyAmount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_type='deposit_apply' AND customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit_used';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit_apply';"));
            Assert.Equal(2L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
        });
    }


    [Fact]
    public void Concurrent_deposit_application_and_debt_payment_cannot_settle_the_same_debt_twice()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 4);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-concurrent-mixed-settlement-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            var settlementAmount = variant.SalePriceToman / 2 + 1;
            service.AddDeposit(customerId, settlementAmount, "بیعانه برای رقابت تسویه",
                "stage61-concurrent-mixed-settlement-fund", manager);

            using var start = new ManualResetEventSlim(false);
            Task<(string Operation, Exception? Error)> ApplyDepositConcurrently() => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.ApplyDepositToDebt(customerId, settlementAmount,
                        "stage61-concurrent-mixed-settlement-apply", manager);
                    return ("deposit_apply", (Exception?)null);
                }
                catch (Exception error)
                {
                    return ("deposit_apply", error);
                }
            });
            Task<(string Operation, Exception? Error)> PayDebtConcurrently() => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.ReceiveDebtPayment(customerId, settlementAmount, "نقدی", "تسویه هم‌زمان",
                        "stage61-concurrent-mixed-settlement-payment", manager);
                    return ("payment", (Exception?)null);
                }
                catch (Exception error)
                {
                    return ("payment", error);
                }
            });

            var apply = ApplyDepositConcurrently();
            var payment = PayDebtConcurrently();
            start.Set();
            var results = Task.WhenAll(apply, payment).GetAwaiter().GetResult();

            var winner = Assert.Single(results, result => result.Error is null);
            var rejected = Assert.Single(results, result => result.Error is not null);
            Assert.IsType<InvalidOperationException>(rejected.Error);
            Assert.Contains("مانده بدهی", rejected.Error!.Message, StringComparison.Ordinal);

            Assert.Equal(variant.SalePriceToman - settlementAmount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(winner.Operation == "deposit_apply" ? 0L : settlementAmount, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(winner.Operation == "deposit_apply" ? 1L : 0L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit_used';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(2L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action IN ('customer.deposit_apply','customer.payment');"));
        });
    }


    [Fact]
    public void Customer_save_normalizes_mobile_and_updates_existing_customer_without_duplicates()
    {
        WithDatabase(database =>
        {
            var service = new CustomerService(database);
            var firstId = service.Save(" 090-0000-0063 ", "  مشتری اول  ", "یادداشت اول");
            var secondId = service.Save("09000000063", "مشتری به‌روزشده", "یادداشت جدید");
            var persianDigitId = service.Save("۰۹۰۰۰۰۰۰۰۶۳", "مشتری به‌روزشده", "یادداشت جدید");

            Assert.Equal(firstId, secondId);
            Assert.Equal(firstId, persianDigitId);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM customers;"));
            Assert.Equal("09000000063", ScalarText(database,
                "SELECT mobile FROM customers WHERE id=" + firstId + ";"));
            Assert.Equal("مشتری به‌روزشده", ScalarText(database,
                "SELECT full_name FROM customers WHERE id=" + firstId + ";"));
            Assert.Equal("یادداشت جدید", ScalarText(database,
                "SELECT note FROM customers WHERE id=" + firstId + ";"));
        });
    }

    [Fact]
    public void Customer_save_rejects_invalid_mobile_and_blank_name_without_persistence()
    {
        WithDatabase(database =>
        {
            var service = new CustomerService(database);
            Assert.Throws<InvalidOperationException>(() => service.Save("090123", "نام معتبر"));
            Assert.Throws<InvalidOperationException>(() => service.Save("mobile-invalid", "نام معتبر"));
            Assert.Throws<InvalidOperationException>(() => service.Save("++09000000063", "نام معتبر"));
            Assert.Throws<InvalidOperationException>(() => service.Save("090000000+63", "نام معتبر"));
            Assert.Throws<InvalidOperationException>(() => service.Save("abc09000000063", "نام معتبر"));
            Assert.Throws<InvalidOperationException>(() => service.Save("09000000064", "   "));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customers;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customers WHERE mobile='09000000064';"));
        });
    }

    [Fact]
    public void Customer_search_matches_mobile_and_name_but_excludes_inactive_customers()
    {
        WithDatabase(database =>
        {
            var (_, defaultCustomerId, _) = CreateContext(database);
            var service = new CustomerService(database);
            var visibleId = service.Save("09000000064", "Visible QA Customer");
            var inactiveId = service.Save("09000000065", "Inactive QA Customer");
            Execute(database, "UPDATE customers SET is_active=0 WHERE id=" + inactiveId + ";");

            Assert.Contains(service.Search("Visible QA"), x => x.Id == visibleId);
            Assert.Contains(service.Search("00000064"), x => x.Id == visibleId);
            Assert.DoesNotContain(service.Search("Inactive QA"), x => x.Id == inactiveId);
            Assert.DoesNotContain(service.Search(), x => x.Id == inactiveId);
            Assert.Contains(service.Search(), x => x.Id == defaultCustomerId);
        });
    }

    [Fact]
    public void Customer_statement_returns_newest_entries_first_and_preserves_sale_invoice_link()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-customer-statement-sale", customerId, shiftId, "qa-stage61");
            var service = new CustomerService(database);
            service.AddDeposit(customerId, 500, "واریز برای صورت‌حساب", "stage61-statement-deposit", manager);
            service.ReceiveDebtPayment(customerId, 1, "نقدی", "پرداخت جزئی", "stage61-statement-payment", manager);

            var statement = service.GetStatement(customerId);
            Assert.Equal(3, statement.Count);
            Assert.Equal(new[] { "payment", "deposit", "debt" }, statement.Select(x => x.EntryType).ToArray());
            Assert.Equal(1L, statement[0].AmountToman);
            Assert.Equal(500L, statement[1].AmountToman);
            Assert.Equal(variant.SalePriceToman, statement[2].AmountToman);
            Assert.Equal(invoice, statement[2].InvoiceNumber);
            Assert.Null(statement[0].InvoiceNumber);
            Assert.Null(statement[1].InvoiceNumber);
            Assert.Equal(2, service.GetStatement(customerId, 2).Count);
        });
    }

    [Fact]
    public void Customer_statement_clamps_limit_to_one_through_two_thousand()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            using (var db = database.OpenConnection())
            using (var tx = db.BeginTransaction())
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO customer_ledger(customer_id,sale_id,entry_type,amount_toman,note) VALUES($customer,NULL,'deposit',1,'statement-limit-qa');";
                cmd.Parameters.AddWithValue("$customer", customerId);
                for (var i = 0; i < 2001; i++) cmd.ExecuteNonQuery();
                tx.Commit();
            }

            var service = new CustomerService(database);
            Assert.Single(service.GetStatement(customerId, 0));
            Assert.Single(service.GetStatement(customerId, -25));
            Assert.Equal(2000, service.GetStatement(customerId, 5000).Count);
        });
    }


    [Fact]
    public void Sales_rejects_closed_shift_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Execute(database, $"UPDATE shift_sessions SET status='closed',closed_by='qa-stage61',closed_at=CURRENT_TIMESTAMP WHERE id={shiftId};");
            var sales = new SalesService(database);
            var operationKey = "stage61-closed-shift-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_inactive_seller_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-stage61';");
            var sales = new SalesService(database);
            const string operationKey = "stage61-inactive-seller-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_another_active_user_using_sellers_shift_without_persisting_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-stage61-other','QA Stage61 Other Seller','qa-only','seller',1);");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-cross-user-shift-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61-other"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_inactive_customer_for_cash_sale_without_persisting_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Execute(database, $"UPDATE customers SET is_active=0 WHERE id={customerId};");
            var sales = new SalesService(database);
            const string operationKey = "stage61-inactive-customer-cash-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_replay_returns_original_invoice_after_customer_is_deactivated()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-after-customer-deactivation";
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Execute(database, $"UPDATE customers SET is_active=0 WHERE id={customerId};");
            var replay = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-customer-deactivation');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-customer-deactivation');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }


    [Fact]
    public void Sales_replay_returns_original_invoice_after_shift_is_closed()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-after-shift-close";
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Execute(database, $"UPDATE shift_sessions SET status='closed',closed_by='qa-stage61',closed_at=CURRENT_TIMESTAMP WHERE id={shiftId};");
            var replay = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-shift-close');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_returns_original_invoice_after_seller_is_deactivated()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-after-seller-deactivation";
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-stage61';");
            var replay = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-seller-deactivation');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_failed_insufficient_stock_does_not_reserve_operation_key_and_can_be_retried_after_restock()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-retry-after-stock-restock";
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=1;");
            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(lines, 0, payments,
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));

            Execute(database, "UPDATE variants SET stock_quantity=1 WHERE id=1;");
            var invoice = sales.CommitSale(lines, 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.False(string.IsNullOrWhiteSpace(invoice));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
        });
    }

    [Fact]
    public void Sales_rejects_missing_shift_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-missing-shift-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, null, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_unknown_shift_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-unknown-shift-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId + 100000, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }


    [Fact]
    public void Sales_rejects_inactive_variant_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1;");
            var sales = new SalesService(database);
            const string operationKey = "stage61-inactive-variant-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_negative_discount_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-negative-discount-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], -1, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_discount_above_subtotal_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-excessive-discount-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], variant.SalePriceToman + 1,
                payments, operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_negative_payment_allocation_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-negative-payment-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", -1, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_missing_payment_allocations_for_nonzero_sale_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-missing-payments-no-effects";

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, Array.Empty<PaymentAllocation>(),
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }


    [Fact]
    public void Sales_rejects_unknown_payment_method_title_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-unknown-payment-title-no-effects";
            var payments = new[] { new PaymentAllocation("روش پرداخت ثبت‌نشده", variant.SalePriceToman) };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_unknown_payment_method_id_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-unknown-payment-id-no-effects";
            var payments = new[] { new PaymentAllocation("روش ناشناخته", variant.SalePriceToman, "unknown-method-id") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_zero_payment_for_nonzero_sale_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-zero-payment-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", 0, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_blank_operation_key_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, "   ",
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }

    [Fact]
    public void Sales_rejects_operation_key_longer_than_128_characters_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var operationKey = new string('k', 129);

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(variant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
        });
    }


    [Fact]
    public void Sales_rejects_unknown_variant_snapshot_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1) with { Id = 999999 };
            var sales = new SalesService(database);
            const string operationKey = "stage61-unknown-variant-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.True(Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;") > 0);
        });
    }

    [Fact]
    public void Sales_rejects_negative_unit_price_snapshot_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1) with { SalePriceToman = -1 };
            var sales = new SalesService(database);
            const string operationKey = "stage61-negative-unit-price-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", 0, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.True(Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;") > 0);
        });
    }

    [Fact]
    public void Sales_rejects_stale_catalog_price_without_persisting_any_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var cartSnapshot = LoadVariant(database, 1);
            var changedPrice = checked(cartSnapshot.SalePriceToman + 100);
            Execute(database, $"UPDATE variants SET sale_price_toman={changedPrice} WHERE id={cartSnapshot.Id};");
            var sales = new SalesService(database);
            const string operationKey = "stage61-stale-catalog-price-no-effects";
            var payments = new[] { new PaymentAllocation("نقدی", cartSnapshot.SalePriceToman, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = cartSnapshot }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(cartSnapshot.StockQuantity, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={cartSnapshot.Id};"));
        });
    }

    [Fact]
    public void Sales_rejects_inactive_parent_product_and_forged_product_identity_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            var forgedProduct = variant with { ProductId = variant.ProductId + 999 };
            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = forgedProduct }], 0, payments,
                "stage61-forged-product-identity", customerId, shiftId, "qa-stage61"));

            Execute(database, $"UPDATE products SET is_active=0 WHERE id={variant.ProductId};");
            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                "stage61-inactive-parent-product", customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(variant.StockQuantity, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={variant.Id};"));
        });
    }

    [Fact]
    public void Sales_duplicate_cart_lines_cannot_overdraw_one_variant_or_leave_partial_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            Execute(database, "UPDATE variants SET stock_quantity=1 WHERE id=1;");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-duplicate-lines-stock-rollback";
            var lines = new[] { new CartLine { Variant = variant }, new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman * 2, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                lines, 0, payments, operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_persists_exact_line_snapshots_and_matching_stock_movement()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            Execute(database, "UPDATE variants SET stock_quantity=2 WHERE id=1;");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-line-snapshot-integrity";
            var line = new CartLine { Variant = variant, Quantity = 2 };
            var total = variant.SalePriceToman * 2;
            var payments = new[] { new PaymentAllocation("نقدی", total, "cash") };

            var invoice = sales.CommitSale([line], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.False(string.IsNullOrWhiteSpace(invoice));
            Assert.Equal(variant.Name, ScalarText(database, "SELECT product_name_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(variant.Barcode, ScalarText(database, "SELECT barcode_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(2L, Scalar(database, "SELECT quantity FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(variant.SalePriceToman, Scalar(database, "SELECT unit_price_toman FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(total, Scalar(database, "SELECT line_total_toman FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(-2L, Scalar(database, "SELECT quantity_delta FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-line-snapshot-integrity');"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Cart_line_quantity_clamps_to_available_stock_and_minimum_one()
    {
        WithDatabase(database =>
        {
            var variant = LoadVariant(database, 1);
            var line = new CartLine { Variant = variant };

            line.Quantity = variant.StockQuantity + 10;
            Assert.Equal(variant.StockQuantity, line.Quantity);

            line.Quantity = 0;
            Assert.Equal(1, line.Quantity);

            line.Quantity = -5;
            Assert.Equal(1, line.Quantity);
        });
    }


    [Fact]
    public void Sales_replay_rejects_changed_product_name_snapshot_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-name-snapshot-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");
            var changed = variant with { Name = variant.Name + " (changed)" };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = changed }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, $"SELECT invoice_number FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.Name, ScalarText(database, "SELECT product_name_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-name-snapshot-change');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_barcode_snapshot_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-barcode-snapshot-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");
            var changed = variant with { Barcode = variant.Barcode + "-changed" };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = changed }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, $"SELECT invoice_number FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.Barcode, ScalarText(database, "SELECT barcode_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-barcode-snapshot-change');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_size_snapshot_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-size-snapshot-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");
            var changed = variant with { Size = "snapshot-size-changed" };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = changed }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, $"SELECT invoice_number FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.Size, ScalarText(database, "SELECT size_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-size-snapshot-change');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_color_snapshot_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-color-snapshot-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");
            var changed = variant with { Color = "snapshot-color-changed" };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = changed }], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, $"SELECT invoice_number FROM sales WHERE operation_key='{operationKey}';"));
            Assert.Equal(variant.Color, ScalarText(database, "SELECT color_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-color-snapshot-change');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_returns_original_invoice_when_catalog_changes_but_cart_snapshot_is_unchanged()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-original-catalog-snapshot";
            var originalLine = new CartLine { Variant = variant };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([originalLine], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Execute(database, $"UPDATE products SET name='Catalog name changed' WHERE id={variant.ProductId};");
            Execute(database, $"UPDATE variants SET barcode='catalog-barcode-changed',size='catalog-size-changed',color='catalog-color-changed',sale_price_toman={variant.SalePriceToman + 500} WHERE id={variant.Id};");

            var replay = sales.CommitSale([originalLine], 0, payments, operationKey,
                customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(variant.Name, ScalarText(database, "SELECT product_name_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-original-catalog-snapshot');"));
            Assert.Equal(variant.Barcode, ScalarText(database, "SELECT barcode_snapshot FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-original-catalog-snapshot');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
        });
    }

    [Fact]
    public void Shift_payment_totals_follow_stable_groups_after_system_method_renames()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var seller = LoadSession(database, "qa-stage61");
            var registry = new PaymentMethodService(database);
            registry.Rename("cash", "وجه نقدی جدید", manager);
            registry.Rename("card", "کارت بانکی جدید", manager);
            registry.Rename("store_credit", "بدهی فروشگاه", manager);

            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("وجه نقدی جدید", variant.SalePriceToman, "cash")],
                "stage61-shift-renamed-cash", customerId, shiftId, "qa-stage61");
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت بانکی جدید", variant.SalePriceToman, "card")],
                "stage61-shift-renamed-card", customerId, shiftId, "qa-stage61");
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("بدهی فروشگاه", variant.SalePriceToman, "store_credit")],
                "stage61-shift-renamed-credit", customerId, shiftId, "qa-stage61");

            var shifts = new ShiftService(database);
            var snapshot = shifts.GetSnapshot(shiftId, seller);
            Assert.NotNull(snapshot);
            Assert.Equal(variant.SalePriceToman, snapshot.CashSales);
            Assert.Equal(variant.SalePriceToman, snapshot.CardSales);
            Assert.Equal(variant.SalePriceToman, snapshot.CreditSales);
            Assert.Equal(variant.SalePriceToman, snapshot.ExpectedCash);

            var closed = shifts.CloseShift(seller, shiftId, variant.SalePriceToman);
            Assert.Equal(variant.SalePriceToman, closed.CashSales);
            Assert.Equal(variant.SalePriceToman, closed.CardSales);
            Assert.Equal(variant.SalePriceToman, closed.CreditSales);
            Assert.Equal(variant.SalePriceToman, closed.ExpectedCash);
        });
    }


    [Fact]
    public void Sale_payment_insert_failure_rolls_back_invoice_operation_key_and_stock()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var initialStock = variant.StockQuantity;
            Execute(database, """
                CREATE TRIGGER reject_stage61_sale_payment
                BEFORE INSERT ON sale_payments
                BEGIN
                    SELECT RAISE(ABORT, 'sale payment unavailable');
                END;
                """);

            var sales = new SalesService(database);
            const string operationKey = "stage61-payment-insert-rollback";
            Assert.Throws<SqliteException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, shiftId: shiftId, createdBy: "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-payment-insert-rollback';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Null(sales.FindCommittedInvoiceByOperationKey(operationKey));
        });
    }

    [Fact]
    public void Customer_ledger_insert_failure_rolls_back_mixed_credit_sale_and_all_prior_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 2);
            var initialStock = variant.StockQuantity;
            Execute(database, """
                CREATE TRIGGER reject_stage61_customer_debt
                BEFORE INSERT ON customer_ledger
                WHEN NEW.entry_type='debt'
                BEGIN
                    SELECT RAISE(ABORT, 'customer ledger unavailable');
                END;
                """);

            var sales = new SalesService(database);
            const string operationKey = "stage61-ledger-insert-rollback";
            Assert.Throws<SqliteException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [
                    new PaymentAllocation("نقدی", variant.SalePriceToman - 1, "cash"),
                    new PaymentAllocation("نسیه", 1, "store_credit")
                ],
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-ledger-insert-rollback';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='debt';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Null(sales.FindCommittedInvoiceByOperationKey(operationKey));
        });
    }

    [Fact]
    public void Sale_line_insert_failure_rolls_back_payment_credit_stock_and_invoice_records()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 2);
            var initialStock = variant.StockQuantity;
            Execute(database, """
                CREATE TRIGGER reject_stage61_sale_line
                BEFORE INSERT ON sale_lines
                BEGIN
                    SELECT RAISE(ABORT, 'sale line unavailable');
                END;
                """);

            var sales = new SalesService(database);
            const string operationKey = "stage61-line-insert-rollback";
            Assert.Throws<SqliteException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [
                    new PaymentAllocation("نقدی", variant.SalePriceToman - 1, "cash"),
                    new PaymentAllocation("نسیه", 1, "store_credit")
                ],
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-line-insert-rollback';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='debt';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Null(sales.FindCommittedInvoiceByOperationKey(operationKey));
        });
    }

    [Fact]
    public void Concurrent_provider_method_registration_with_same_normalized_title_creates_one_method_and_audit()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var firstRegistry = new PaymentMethodService(database);
            var secondRegistry = new PaymentMethodService(database);
            using var start = new ManualResetEventSlim(false);

            Task<bool> AddConcurrently(PaymentMethodService registry) => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    registry.AddProviderCreditMethod("  Concurrent Provider  ", manager);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            });

            var first = AddConcurrently(firstRegistry);
            var second = AddConcurrently(secondRegistry);
            start.Set();
            var outcomes = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.Single(outcomes, succeeded => succeeded);
            Assert.Single(firstRegistry.GetAll(), method => method.Title == "Concurrent Provider");
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method' AND action='payment_method.created';"));
        });
    }

    [Fact]
    public void Concurrent_provider_method_renames_to_same_title_commit_once_without_duplicate_registration()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var first = registry.AddProviderCreditMethod("Concurrent Rename A", manager);
            var second = registry.AddProviderCreditMethod("Concurrent Rename B", manager);
            using var start = new ManualResetEventSlim(false);

            Task<bool> RenameConcurrently(string methodId) => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    registry.Rename(methodId, "  Shared Concurrent Title  ", manager);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            });

            var firstRename = RenameConcurrently(first.MethodId);
            var secondRename = RenameConcurrently(second.MethodId);
            start.Set();
            var outcomes = Task.WhenAll(firstRename, secondRename).GetAwaiter().GetResult();

            Assert.Single(outcomes, succeeded => succeeded);
            Assert.Single(registry.GetAll(), method => method.Title == "Shared Concurrent Title");
            Assert.Equal(3L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
            var storedFirst = registry.GetAll().Single(method => method.MethodId == first.MethodId);
            var storedSecond = registry.GetAll().Single(method => method.MethodId == second.MethodId);
            Assert.Contains(storedFirst.Title, new[] { "Concurrent Rename A", "Shared Concurrent Title" });
            Assert.Contains(storedSecond.Title, new[] { "Concurrent Rename B", "Shared Concurrent Title" });
            Assert.NotEqual(storedFirst.Title, storedSecond.Title);
        });
    }

    [Fact]
    public void Invoice_management_search_lists_active_and_cancelled_sales_with_audit_details()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant, Quantity = 1 }], 0,
                [new PaymentAllocation("cash", variant.SalePriceToman, "cash")],
                "stage61-invoice-management-history", customerId, shiftId, "qa-stage61");

            var service = new InvoiceManagementService(database);
            var active = Assert.Single(service.Search(invoice, "active"));
            Assert.Equal(invoice, active.InvoiceNumber);
            Assert.False(active.IsCancelled);
            Assert.Equal("QA Stage61 Customer", active.CustomerName);
            Assert.Equal(1, active.ItemCount);
            Assert.All(active.InvoiceNumberDisplay, ch => Assert.InRange(ch, '\u06F0', '\u06F9'));
            Assert.Matches(@"^[\u06F0-\u06F9]{4}/[\u06F0-\u06F9]{2}/[\u06F0-\u06F9]{2} [\u06F0-\u06F9]{2}:[\u06F0-\u06F9]{2}$", active.CreatedAtDisplay);
            Assert.Contains(active.TotalTomanDisplay, ch => ch >= '\u06F0' && ch <= '\u06F9');
            var persianInvoice = string.Concat(invoice.Select(ch => (char)('\u06F0' + ch - '0')));
            Assert.Single(service.Search(persianInvoice, "active"));

            Assert.Equal(invoice, new SalesService(database).CancelInvoice(invoice, manager, "invoice management test cancellation"));
            Assert.Empty(service.Search(invoice, "active"));
            var cancelled = Assert.Single(service.Search(invoice, "cancelled"));
            Assert.True(cancelled.IsCancelled);
            Assert.Equal("qa-manager", cancelled.CancelledBy);
            Assert.Equal("invoice management test cancellation", cancelled.CancellationReason);
            Assert.Single(service.Search("QA Stage61 Customer", "all"));
        });
    }


    private static (long UserId, long CustomerId, long ShiftId) CreateContext(PosDatabase database)
    {
        using var db = database.OpenConnection();
        using var user = db.CreateCommand();
        user.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-stage61','QA Stage61','qa-only','seller',1); SELECT last_insert_rowid();";
        var userId = Convert.ToInt64(user.ExecuteScalar());

        using (var manager = db.CreateCommand())
        {
            manager.CommandText = "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-manager','QA Stage61 Manager','qa-only','manager',1);";
            manager.ExecuteNonQuery();
        }

        using var customer = db.CreateCommand();
        customer.CommandText = "INSERT INTO customers(mobile,full_name) VALUES('09000000061','QA Stage61 Customer'); SELECT last_insert_rowid();";
        var customerId = Convert.ToInt64(customer.ExecuteScalar());

        using var shift = db.CreateCommand();
        shift.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) VALUES($user,'qa-stage61',0); SELECT last_insert_rowid();";
        shift.Parameters.AddWithValue("$user", userId);
        var shiftId = Convert.ToInt64(shift.ExecuteScalar());
        return (userId, customerId, shiftId);
    }

    private static UserSession LoadSession(PosDatabase database, string username)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,username,display_name,role FROM app_users WHERE username=$username COLLATE NOCASE AND is_active=1";
        cmd.Parameters.AddWithValue("$username", username);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read(), $"Active test user '{username}' not found.");
        return new UserSession(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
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

    private static string? ScalarText(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar());
    }


    [Fact]
    public void Customer_debt_payment_operation_key_reuse_with_different_amount_is_rejected_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 4);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-debt-payment-key-amount-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            var originalAmount = variant.SalePriceToman / 4;
            var changedAmount = originalAmount + 1;
            const string operationKey = "stage61-debt-payment-key-amount-001";
            const string note = "دریافت با شناسه ثابت";

            service.ReceiveDebtPayment(customerId, originalAmount, "نقدی", note, operationKey, manager);

            var error = Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, changedAmount, "نقدی", note, operationKey, manager));
            Assert.Contains("شناسه عملیات", error.Message);

            Assert.Equal(variant.SalePriceToman - originalAmount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-debt-payment-key-amount-001' AND operation_type='payment' AND amount_toman=" + originalAmount + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.payment';"));
        });
    }

    [Fact]
    public void Customer_debt_payment_operation_key_cannot_be_replayed_by_a_different_manager()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-manager-2','QA Stage61 Manager 2','qa-only','manager',1);");
            var firstManager = LoadSession(database, "qa-manager");
            var secondManager = LoadSession(database, "qa-manager-2");
            var variant = LoadVariant(database, 1);

            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-debt-payment-actor-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            const string operationKey = "stage61-debt-payment-actor-001";
            var amount = variant.SalePriceToman / 2;
            service.ReceiveDebtPayment(customerId, amount, "نقدی", "پرداخت مدیر اول", operationKey, firstManager);

            var error = Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, amount, "نقدی", "پرداخت مدیر اول", operationKey, secondManager));
            Assert.Contains("شناسه عملیات", error.Message);

            Assert.Equal(variant.SalePriceToman - amount, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-debt-payment-actor-001' AND actor='qa-manager';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-debt-payment-actor-001' AND actor='qa-manager-2';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='payment';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.payment' AND actor='qa-manager';"));
        });
    }

    [Fact]
    public void Customer_financial_operation_key_cannot_be_reused_across_operation_types()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-cross-type-operation-key-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            const string operationKey = "stage61-cross-type-operation-key-001";
            service.AddDeposit(customerId, 1000, "بیعانه اولیه", operationKey, manager);

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, 500, "نقدی", "تلاش با شناسه تکراری", operationKey, manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.ApplyDepositToDebt(customerId, 500, operationKey, manager));

            Assert.Equal(1000L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(variant.SalePriceToman, Scalar(database,
                "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='" + operationKey + "';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type IN ('payment','deposit_used');"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action IN ('customer.payment','customer.deposit_apply');"));
        });
    }



    [Fact]
    public void Concurrent_distinct_deposit_additions_cannot_overflow_customer_balance()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            const long maximum = long.MaxValue;
            Execute(database,
                "UPDATE customers SET deposit_balance_toman=" + (maximum - 100) + " WHERE id=" + customerId + ";");

            var service = new CustomerService(database);
            using var start = new ManualResetEventSlim(false);
            Task<Exception?> AddConcurrently(string operationKey) => Task.Run(() =>
            {
                start.Wait();
                try
                {
                    service.AddDeposit(customerId, 80, "افزایش هم‌زمان نزدیک سقف", operationKey, manager);
                    return null;
                }
                catch (Exception error)
                {
                    return error;
                }
            });

            var first = AddConcurrently("stage61-concurrent-deposit-overflow-001");
            var second = AddConcurrently("stage61-concurrent-deposit-overflow-002");
            start.Set();
            var errors = Task.WhenAll(first, second).GetAwaiter().GetResult();

            Assert.Single(errors, error => error is null);
            var rejected = Assert.IsType<InvalidOperationException>(
                Assert.Single(errors, error => error is not null));
            Assert.Contains("ظرفیت مانده", rejected.Message, StringComparison.Ordinal);

            Assert.Equal(maximum - 20, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + " AND operation_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }



    [Fact]
    public void Customer_financial_operation_key_cannot_be_reused_for_another_customer()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            var secondCustomerId = service.Save("09000000062", "QA Stage61 Customer 2");
            const string operationKey = "stage61-cross-customer-operation-key";
            service.AddDeposit(customerId, 1200, "بیعانه", operationKey, manager);

            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(secondCustomerId, 1200, "بیعانه", operationKey, manager));

            Assert.Equal(1200L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + secondCustomerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='" + operationKey + "';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }

    [Fact]
    public void Customer_financial_operations_reject_inactive_customer_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-inactive-customer-sale", customerId, shiftId, "qa-stage61");
            Execute(database, "UPDATE customers SET is_active=0 WHERE id=" + customerId + ";");

            var service = new CustomerService(database);
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 100, "مشتری غیرفعال", "stage61-inactive-customer-deposit", manager));
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceiveDebtPayment(customerId, 100, "نقدی", "مشتری غیرفعال", "stage61-inactive-customer-payment", manager));

            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='debt';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action IN ('customer.deposit','customer.payment');"));
        });
    }

    [Fact]
    public void Customer_financial_operation_key_accepts_128_characters_and_rejects_129_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            var validKey = new string('k', 128);
            var invalidKey = new string('x', 129);

            service.AddDeposit(customerId, 250, "مرز طول شناسه", validKey, manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 250, "شناسه بیش از حد", invalidKey, manager));

            Assert.Equal(250L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }

    [Fact]
    public void Customer_deposit_replay_normalizes_operation_key_and_note_whitespace()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);

            service.AddDeposit(customerId, 375, "  توضیح ثابت  ", "  stage61-normalized-replay-key  ", manager);
            service.AddDeposit(customerId, 375, "توضیح ثابت", "stage61-normalized-replay-key", manager);

            Assert.Equal(375L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='stage61-normalized-replay-key';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }

    [Fact]
    public void Customer_financial_operation_replay_is_rejected_after_manager_revocation()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            const string operationKey = "stage61-manager-revoked-replay";
            service.AddDeposit(customerId, 640, "ثبت اولیه", operationKey, manager);
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");

            Assert.Throws<UnauthorizedAccessException>(() =>
                service.AddDeposit(customerId, 640, "ثبت اولیه", operationKey, manager));

            Assert.Equal(640L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE operation_key='" + operationKey + "';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }


    [Fact]
    public void Customer_save_upsert_preserves_existing_deposit_and_ledger_history()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            service.AddDeposit(customerId, 725, "سابقه مالی", "stage61-save-preserve-finance", manager);

            var savedId = service.Save("09000000061", "نام به‌روزشده", "یادداشت جدید");

            Assert.Equal(customerId, savedId);
            var customer = Assert.Single(service.Search("09000000061"));
            Assert.Equal("نام به‌روزشده", customer.FullName);
            Assert.Equal("یادداشت جدید", customer.Note);
            Assert.Equal(725L, customer.DepositToman);
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
        });
    }

    [Fact]
    public void Customer_search_reports_net_debt_and_deposit_balance_independently()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-search-financial-balances-sale", customerId, shiftId, "qa-stage61");

            var service = new CustomerService(database);
            service.ReceiveDebtPayment(customerId, 10, "نقدی", "پرداخت جزئی",
                "stage61-search-financial-balances-payment", manager);
            service.AddDeposit(customerId, 325, "بیعانه", "stage61-search-financial-balances-deposit", manager);

            var customer = Assert.Single(service.Search("09000000061"));
            Assert.Equal(variant.SalePriceToman - 10, customer.BalanceToman);
            Assert.Equal(325L, customer.DepositToman);
        });
    }

    [Fact]
    public void Customer_search_trims_query_whitespace_before_matching()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var service = new CustomerService(database);

            var matches = service.Search("  QA Stage61 Customer  ");

            var customer = Assert.Single(matches);
            Assert.Equal(customerId, customer.Id);
            Assert.Equal("QA Stage61 Customer", customer.FullName);
        });
    }

    [Fact]
    public void Customer_statement_for_unknown_customer_returns_no_entries()
    {
        WithDatabase(database =>
        {
            var service = new CustomerService(database);

            Assert.Empty(service.GetStatement(long.MaxValue));
        });
    }

    [Fact]
    public void Customer_financial_note_accepts_500_characters_and_rejects_501_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, _) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new CustomerService(database);
            var acceptedNote = new string('ن', 500);
            var rejectedNote = new string('ن', 501);

            service.AddDeposit(customerId, 450, acceptedNote,
                "stage61-note-length-500", manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.AddDeposit(customerId, 450, rejectedNote,
                    "stage61-note-length-501", manager));

            Assert.Equal(450L, Scalar(database,
                "SELECT deposit_balance_toman FROM customers WHERE id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_operations WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='customer' AND action='customer.deposit';"));
            Assert.Contains(acceptedNote, ScalarText(database,
                "SELECT note FROM customer_ledger WHERE customer_id=" + customerId + " AND entry_type='deposit';"));
        });
    }


    [Fact]
    public void Payment_method_cannot_deactivate_the_last_active_method_without_audit_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            Execute(database, "UPDATE payment_methods SET is_active=0 WHERE method_id<>'cash';");
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            var error = Assert.Throws<InvalidOperationException>(() =>
                registry.SetActive("cash", false, manager));

            Assert.Equal("حداقل یک روش پرداخت باید فعال باقی بماند.", error.Message);
            Assert.True(registry.GetAll().Single(x => x.MethodId == "cash").IsActive);
            Assert.Single(registry.GetActive());
            Assert.Equal(auditBefore, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Payment_method_move_rejects_invalid_direction_without_mutation_or_audit()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var before = registry.GetAll().Select(x => x.MethodId).ToArray();
            var auditBefore = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                registry.Move("cash", 0, manager));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                registry.Move("cash", 2, manager));

            Assert.Equal(before, registry.GetAll().Select(x => x.MethodId).ToArray());
            Assert.Equal(auditBefore, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Payment_method_resolution_prefers_stable_id_after_title_change()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("عنوان اولیه ارائه‌دهنده", manager);
            registry.Rename(provider.MethodId, "عنوان جدید ارائه‌دهنده", manager);

            var resolved = registry.Resolve(new PaymentAllocation(
                "عنوان قدیمی ارائه‌دهنده", 100, provider.MethodId));

            Assert.Equal(provider.MethodId, resolved.MethodId);
            Assert.Equal("عنوان جدید ارائه‌دهنده", resolved.Title);
            Assert.Equal("provider_credit", resolved.MethodGroup);
        });
    }

    [Fact]
    public void Payment_method_resolution_by_title_trims_whitespace_and_ignores_case()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("Provider Lookup Alpha", manager);

            var resolved = registry.Resolve(new PaymentAllocation(
                "  PROVIDER LOOKUP ALPHA  ", 100, null));

            Assert.Equal(provider.MethodId, resolved.MethodId);
            Assert.Equal(provider.Title, resolved.Title);
        });
    }

    [Fact]
    public void Payment_method_get_active_excludes_disabled_methods_but_get_all_retains_them()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("روش اعتباری غیرفعال", manager);

            registry.SetActive(provider.MethodId, false, manager);

            Assert.DoesNotContain(registry.GetActive(), x => x.MethodId == provider.MethodId);
            var persisted = Assert.Single(registry.GetAll(), x => x.MethodId == provider.MethodId);
            Assert.False(persisted.IsActive);
            Assert.Equal("provider_credit", persisted.MethodGroup);
        });
    }


    [Fact]
    public void Sales_rejects_disabled_provider_payment_method_without_sale_or_stock_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("روش اعتباری غیرفعال برای فروش", manager);
            registry.SetActive(provider.MethodId, false, manager);
            var variant = LoadVariant(database, 1);
            var stockBefore = variant.StockQuantity;
            var salesBefore = Scalar(database, "SELECT COUNT(*) FROM sales;");
            var movementsBefore = Scalar(database, "SELECT COUNT(*) FROM stock_movements;");

            var error = Assert.Throws<InvalidOperationException>(() =>
                new SalesService(database).CommitSale(
                    [new CartLine { Variant = variant }], 0,
                    [new PaymentAllocation(provider.Title, variant.SalePriceToman, provider.MethodId)],
                    "stage61-disabled-provider-sale", null, shiftId, "qa-stage61"));

            Assert.Contains("غیرفعال", error.Message, StringComparison.Ordinal);
            Assert.Equal(salesBefore, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(stockBefore, Scalar(database,
                "SELECT stock_quantity FROM variants WHERE id=" + variant.Id + ";"));
            Assert.Equal(movementsBefore, Scalar(database, "SELECT COUNT(*) FROM stock_movements;"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM sale_payments WHERE method_id='" + provider.MethodId + "';"));
        });
    }

    [Fact]
    public void Payment_method_resolve_by_id_returns_current_inactive_definition_for_sale_layer_validation()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            var provider = registry.AddProviderCreditMethod("روش اعتباری غیرفعال برای Resolve", manager);
            registry.SetActive(provider.MethodId, false, manager);

            var resolved = registry.Resolve(new PaymentAllocation(
                "عنوان قدیمی", 100, provider.MethodId));

            Assert.Equal(provider.MethodId, resolved.MethodId);
            Assert.Equal(provider.Title, resolved.Title);
            Assert.False(resolved.IsActive);
            Assert.Equal("provider_credit", resolved.MethodGroup);
        });
    }

    [Fact]
    public void Payment_method_resolve_rejects_unknown_stable_id()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var registry = new PaymentMethodService(database);

            var error = Assert.Throws<InvalidOperationException>(() =>
                registry.Resolve(new PaymentAllocation("روش حذف‌شده", 100, "provider-credit:missing")));

            Assert.Contains("تعریف نشده", error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Payment_method_resolve_rejects_unknown_title_without_creating_a_method()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var registry = new PaymentMethodService(database);
            var before = registry.GetAll().Select(x => x.MethodId).ToArray();

            Assert.Throws<InvalidOperationException>(() =>
                registry.Resolve(new PaymentAllocation("روش ناشناخته", 100, null)));

            Assert.Equal(before, registry.GetAll().Select(x => x.MethodId).ToArray());
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }

    [Fact]
    public void Payment_method_move_at_list_boundaries_preserves_order_and_records_audit()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var registry = new PaymentMethodService(database);
            registry.AddProviderCreditMethod("روش مرزی اولویت", manager);
            var before = registry.GetAll().Select(x => x.MethodId).ToArray();
            Assert.True(before.Length >= 2);
            var auditBefore = Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';");

            registry.Move(before[0], -1, manager);
            registry.Move(before[^1], 1, manager);

            Assert.Equal(before, registry.GetAll().Select(x => x.MethodId).ToArray());
            Assert.Equal(auditBefore + 2, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE entity_type='payment_method';"));
        });
    }


    [Fact]
    public void Sales_replay_uses_stable_provider_method_id_after_title_rename()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var provider = methods.AddProviderCreditMethod("ارائه‌دهنده پیش از تغییر نام", manager);
            var variant = LoadVariant(database, 1);
            var payments = new[] { new PaymentAllocation(provider.Title, variant.SalePriceToman, provider.MethodId) };
            var sales = new SalesService(database);

            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0, payments,
                "stage61-provider-rename-replay", null, shiftId, "qa-stage61");
            methods.Rename(provider.MethodId, "ارائه‌دهنده پس از تغییر نام", manager);

            var replay = sales.CommitSale([new CartLine { Variant = variant }], 0, payments,
                "stage61-provider-rename-replay", null, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-provider-rename-replay';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-rename-replay');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-rename-replay');"));
        });
    }

    [Fact]
    public void Sales_rejects_duplicate_stable_payment_method_allocations_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var provider = new PaymentMethodService(database).AddProviderCreditMethod("ارائه‌دهنده تکراری", manager);
            var variant = LoadVariant(database, 1);
            var firstAmount = variant.SalePriceToman / 2;
            var payments = new[]
            {
                new PaymentAllocation("عنوان اول", firstAmount, provider.MethodId),
                new PaymentAllocation("عنوان دوم", variant.SalePriceToman - firstAmount, provider.MethodId)
            };
            var stockBefore = variant.StockQuantity;

            Assert.Throws<InvalidOperationException>(() =>
                new SalesService(database).CommitSale([new CartLine { Variant = variant }], 0, payments,
                    "stage61-duplicate-stable-method", null, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(stockBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
        });
    }

    [Fact]
    public void Sales_rejects_payment_total_mismatch_without_persisting_any_sale_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var stockBefore = variant.StockQuantity;
            var sales = new SalesService(database);
            var underpaid = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman - 1, "cash") };

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, underpaid,
                "stage61-payment-total-mismatch", null, shiftId, "qa-stage61"));

            var overCredit = new[]
            {
                new PaymentAllocation("نسیه", checked(variant.SalePriceToman + 1), "store_credit")
            };
            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, overCredit,
                "stage61-credit-exceeds-invoice", customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments;"));
            Assert.Equal(stockBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created';"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_payment_split_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var first = methods.AddProviderCreditMethod("اعتباری تقسیم اول", manager);
            var second = methods.AddProviderCreditMethod("اعتباری تقسیم دوم", manager);
            var variant = LoadVariant(database, 1);
            var firstAmount = variant.SalePriceToman / 3;
            var originalPayments = new[]
            {
                new PaymentAllocation(first.Title, firstAmount, first.MethodId),
                new PaymentAllocation(second.Title, variant.SalePriceToman - firstAmount, second.MethodId)
            };
            var changedPayments = new[]
            {
                new PaymentAllocation(first.Title, variant.SalePriceToman - firstAmount, first.MethodId),
                new PaymentAllocation(second.Title, firstAmount, second.MethodId)
            };
            var sales = new SalesService(database);
            const string operationKey = "stage61-payment-split-replay";
            sales.CommitSale([new CartLine { Variant = variant }], 0, originalPayments,
                operationKey, null, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() =>
                sales.CommitSale([new CartLine { Variant = variant }], 0, changedPayments,
                    operationKey, null, shiftId, "qa-stage61"));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-payment-split-replay';"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-payment-split-replay');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-payment-split-replay');"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_provider_method_id_even_when_amount_is_unchanged()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var methods = new PaymentMethodService(database);
            var original = methods.AddProviderCreditMethod("ارائه‌دهنده اصلی کلید", manager);
            var replacement = methods.AddProviderCreditMethod("ارائه‌دهنده جایگزین کلید", manager);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-provider-method-id-replay";
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation(original.Title, variant.SalePriceToman, original.MethodId)],
                operationKey, null, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() =>
                sales.CommitSale([new CartLine { Variant = variant }], 0,
                    [new PaymentAllocation(replacement.Title, variant.SalePriceToman, replacement.MethodId)],
                    operationKey, null, shiftId, "qa-stage61"));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-provider-method-id-replay';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-method-id-replay');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-provider-method-id-replay');"));
        });
    }


    [Fact]
    public void Sales_replay_rejects_changed_discount_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-discount-change";
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, null, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 1,
                [new PaymentAllocation("نقدی", variant.SalePriceToman - 1, "cash")],
                operationKey, null, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-discount-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-discount-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-discount-change');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-discount-change');"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_line_quantity_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-quantity-change";
            var invoice = sales.CommitSale([new CartLine { Variant = variant, Quantity = 1 }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, null, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant, Quantity = 2 }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman * 2, "cash")],
                operationKey, null, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-quantity-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-quantity-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT SUM(quantity) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-quantity-change');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-quantity-change');"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_unit_price_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-price-change";
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, null, shiftId, "qa-stage61");
            var changedPrice = variant.SalePriceToman + 1;

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant with { SalePriceToman = changedPrice } }], 0,
                [new PaymentAllocation("نقدی", changedPrice, "cash")],
                operationKey, null, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-price-change';"));
            Assert.Equal(variant.SalePriceToman, Scalar(database, "SELECT unit_price_toman FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-price-change');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-price-change');"));
        });
    }

    [Fact]
    public void Sales_replay_accepts_reordered_cart_lines_without_duplicate_stock_movements()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var first = LoadVariant(database, 1);
            var second = LoadVariant(database, 2);
            var lines = new[] { new CartLine { Variant = first }, new CartLine { Variant = second } };
            var total = checked(first.SalePriceToman + second.SalePriceToman);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-line-order";
            var invoice = sales.CommitSale(lines, 0,
                [new PaymentAllocation("نقدی", total, "cash")],
                operationKey, null, shiftId, "qa-stage61");

            var replay = sales.CommitSale(lines.Reverse().ToArray(), 0,
                [new PaymentAllocation("نقدی", total, "cash")],
                operationKey, null, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-line-order';"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-line-order');"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-line-order');"));
            Assert.Equal(first.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(second.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
        });
    }

    [Fact]
    public void Sales_commit_uses_canonical_payment_title_when_stable_method_id_is_supplied()
    {
        WithDatabase(database =>
        {
            var (_, _, shiftId) = CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var provider = new PaymentMethodService(database).AddProviderCreditMethod("عنوان رسمی ارائه‌دهنده", manager);
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("عنوان قدیمی یا محلی", variant.SalePriceToman, provider.MethodId)],
                "stage61-stable-id-canonical-title", null, shiftId, "qa-stage61");

            Assert.Equal("عنوان رسمی ارائه‌دهنده", ScalarText(database,
                "SELECT method FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(provider.MethodId, ScalarText(database,
                "SELECT method_id FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-stable-id-canonical-title';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-stable-id-canonical-title');"));
        });
    }


    [Fact]
    public void Sales_replay_rejects_changed_actor_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-actor-change";
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, customerId, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                operationKey, customerId, shiftId, "qa-manager"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-actor-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-actor-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-actor-change');"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_customer_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            Execute(database, "INSERT INTO customers(mobile,full_name) VALUES('09000000062','QA Stage61 Alternate Customer');");
            var alternateCustomerId = Scalar(database, "SELECT MAX(id) FROM customers;");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-customer-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                operationKey, alternateCustomerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-customer-change';"));
            Assert.Equal(customerId, Scalar(database, "SELECT customer_id FROM sales WHERE operation_key='stage61-replay-customer-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-customer-change';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_shift_without_duplicate_writes()
    {
        WithDatabase(database =>
        {
            var (userId, customerId, shiftId) = CreateContext(database);
            Execute(database, $"INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman,status,closed_by,closed_at) VALUES({userId},'qa-stage61',0,'closed','qa-stage61',CURRENT_TIMESTAMP);");
            var alternateShiftId = Scalar(database, "SELECT MAX(id) FROM shift_sessions;");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-shift-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                operationKey, customerId, alternateShiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-shift-change';"));
            Assert.Equal(shiftId, Scalar(database, "SELECT shift_id FROM sales WHERE operation_key='stage61-replay-shift-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-shift-change';"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
        });
    }

    [Fact]
    public void Sales_replay_rejects_changed_variant_identity_when_line_total_is_unchanged()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var alternateVariant = LoadVariant(database, 2) with { SalePriceToman = variant.SalePriceToman };
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-variant-change";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                payments, operationKey, customerId, shiftId, "qa-stage61");

            Assert.Throws<InvalidOperationException>(() => sales.CommitSale(
                [new CartLine { Variant = alternateVariant }], 0, payments,
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE operation_key='stage61-replay-variant-change';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-variant-change') AND variant_id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-variant-change') AND variant_id=2;"));
            Assert.Equal(variant.StockQuantity - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(alternateVariant.StockQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
        });
    }

    [Fact]
    public void Sale_audit_failure_rolls_back_invoice_payments_stock_and_operation_key()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var initialStock = variant.StockQuantity;
            Execute(database, """
                CREATE TRIGGER reject_sale_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='sale.created'
                BEGIN
                    SELECT RAISE(ABORT, 'sale audit unavailable');
                END;
                """);

            var sales = new SalesService(database);
            const string operationKey = "stage61-sale-audit-rollback-001";
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };

            Assert.Throws<SqliteException>(() => sales.CommitSale(
                [new CartLine { Variant = variant }], 0, payments,
                operationKey, customerId, shiftId, "qa-stage61"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-sale-audit-rollback-001';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments WHERE sale_id IN (SELECT id FROM sales WHERE operation_key='stage61-sale-audit-rollback-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id IN (SELECT id FROM sales WHERE operation_key='stage61-sale-audit-rollback-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id IN (SELECT id FROM sales WHERE operation_key='stage61-sale-audit-rollback-001');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='debt' AND sale_id IN (SELECT id FROM sales WHERE operation_key='stage61-sale-audit-rollback-001');"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Null(sales.FindCommittedInvoiceByOperationKey(operationKey));
        });
    }

    [Fact]
    public void Sales_replay_returns_committed_invoice_after_stock_reaches_zero_without_new_movements()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            const string operationKey = "stage61-replay-after-stock-depletion";
            var lines = new[] { new CartLine { Variant = variant } };
            var payments = new[] { new PaymentAllocation("نقدی", variant.SalePriceToman, "cash") };
            var invoice = sales.CommitSale(lines, 0, payments, operationKey, customerId, shiftId, "qa-stage61");

            Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=1;");
            var replay = sales.CommitSale(lines, 0, payments, operationKey, customerId, shiftId, "qa-stage61");

            Assert.Equal(invoice, replay);
            Assert.Equal(invoice, sales.FindCommittedInvoiceByOperationKey(operationKey));
            Assert.Null(sales.FindCommittedInvoiceByOperationKey("stage61-missing-operation"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='stage61-replay-after-stock-depletion';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sale_lines WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-stock-depletion');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-stock-depletion');"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE operation_key='stage61-replay-after-stock-depletion');"));
        });
    }


    [Fact]
    public void Multi_variant_sale_cancellation_restores_each_variant_and_records_each_stock_movement()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var first = LoadVariant(database, 1);
            var second = LoadVariant(database, 2);
            var initialFirstStock = first.StockQuantity;
            var initialSecondStock = second.StockQuantity;
            var total = checked(first.SalePriceToman + second.SalePriceToman);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = first }, new CartLine { Variant = second }], 0,
                [new PaymentAllocation("کارتخوان", total, "card")],
                "stage61-cancel-multi-variant-success", customerId, shiftId, seller.Username);

            Assert.Equal(initialFirstStock - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(initialSecondStock - 1L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));

            Assert.Equal(invoice, new SalesService(database).CancelInvoice(invoice, seller, "لغو فاکتور چندقلمی"));

            Assert.Equal(initialFirstStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(initialSecondStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND variant_id=1 AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND variant_id=2 AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL;"));
        });
    }

    [Fact]
    public void Multi_variant_cancellation_rolls_back_earlier_stock_restore_when_later_variant_overflows()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var first = LoadVariant(database, 1);
            var second = LoadVariant(database, 2);
            var total = checked(first.SalePriceToman + second.SalePriceToman);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = first }, new CartLine { Variant = second }], 0,
                [new PaymentAllocation("کارتخوان", total, "card")],
                "stage61-cancel-multi-variant-rollback", customerId, shiftId, seller.Username);
            var firstStockAfterSale = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            const long maximumStock = 2147483647L;
            Execute(database, "UPDATE variants SET stock_quantity=2147483647 WHERE id=2;");

            Assert.Throws<InvalidOperationException>(() =>
                new SalesService(database).CancelInvoice(invoice, seller, "آزمون Rollback چندقلمی"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(firstStockAfterSale, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(maximumStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
        });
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

    [Fact]
    public void CommitSale_rejects_null_collections_and_null_items_before_any_database_write()
    {
        WithDatabase(database =>
        {
            var sales = new SalesService(database);
            var validVariant = new ProductVariant(1, 1, "محصول آزمون", "BAR-1", null, null, 1000, 5);
            var validLines = new[] { new CartLine { Variant = validVariant } };
            var validPayments = new[] { new PaymentAllocation("نقدی", 1000, "cash") };

            Assert.Throws<ArgumentNullException>(() =>
                sales.CommitSale(null!, 0, validPayments, "null-lines"));
            Assert.Throws<ArgumentNullException>(() =>
                sales.CommitSale(validLines, 0, null!, "null-payments"));
            Assert.Throws<InvalidOperationException>(() =>
                sales.CommitSale(new CartLine[] { null! }, 0, validPayments, "null-line-item"));
            Assert.Throws<InvalidOperationException>(() =>
                sales.CommitSale(validLines, 0, new PaymentAllocation[] { null! }, "null-payment-item"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sale_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale'"));
        });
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
    [Fact]
    public void Thermal_receipt_load_uses_saved_sale_snapshots_and_does_not_create_another_sale()
    {
        WithDatabase(database =>
        {
            long variantId;
            using (var db = database.OpenConnection())
            {
                using var find = db.CreateCommand();
                find.CommandText = "SELECT id FROM variants ORDER BY id LIMIT 1";
                variantId = Convert.ToInt64(find.ExecuteScalar());
                using var sale = db.CreateCommand();
                sale.CommandText = """
                    INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,
                        payment_method,received_toman,created_by)
                    VALUES('receipt-test-operation','T-RECEIPT-001',120000,10000,110000,'نقدی',110000,'qa-seller')
                    """;
                sale.ExecuteNonQuery();
                using var line = db.CreateCommand();
                line.CommandText = """
                    INSERT INTO sale_lines(sale_id,variant_id,product_name_snapshot,barcode_snapshot,size_snapshot,
                        color_snapshot,quantity,unit_price_toman,line_total_toman)
                    SELECT id,$variant,'هودی صورتی','123456789','۴۰','صورتی',2,60000,120000
                    FROM sales WHERE invoice_number='T-RECEIPT-001'
                    """;
                line.Parameters.AddWithValue("$variant", variantId);
                line.ExecuteNonQuery();
                using var payment = db.CreateCommand();
                payment.CommandText = """
                    INSERT INTO sale_payments(sale_id,method,amount_toman,status)
                    SELECT id,'نقدی',110000,'ثبت_شده' FROM sales WHERE invoice_number='T-RECEIPT-001'
                    """;
                payment.ExecuteNonQuery();
            }

            var beforeSales = Scalar(database, "SELECT COUNT(*) FROM sales");
            var beforeLines = Scalar(database, "SELECT COUNT(*) FROM sale_lines");
            var receipt = new ReceiptPrintingService(database).LoadReceipt("T-RECEIPT-001");

            Assert.Equal("T-RECEIPT-001", receipt.InvoiceNumber);
            Assert.Equal(120000, receipt.SubtotalToman);
            Assert.Equal(10000, receipt.DiscountToman);
            Assert.Equal(110000, receipt.TotalToman);
            Assert.Single(receipt.Items);
            Assert.Equal("هودی صورتی", receipt.Items[0].Name);
            Assert.Equal("123456789", receipt.Items[0].Barcode);
            Assert.Equal(2, receipt.Items[0].Quantity);
            Assert.Single(receipt.Payments);
            Assert.Equal(110000, receipt.Payments[0].AmountToman);
            Assert.Equal(beforeSales, Scalar(database, "SELECT COUNT(*) FROM sales"));
            Assert.Equal(beforeLines, Scalar(database, "SELECT COUNT(*) FROM sale_lines"));
        });
    }

    [Fact]
    public void Thermal_receipt_layout_supports_only_market_standard_widths_and_includes_saved_totals()
    {
        var receipt = new ReceiptDocument("بوتیک وحید", "رسید فروش", "T-58-80", "2026-12-28",
            250000, 20000, 230000, null, null,
            [new ReceiptItem("لباس کودک", "۴۰", "آبی", "987654321", 2, 125000, 250000)],
            [new ReceiptPayment("کارتخوان", 230000)]);

        var narrow = ReceiptPrintingService.BuildLines(receipt, 58);
        var wide = ReceiptPrintingService.BuildLines(receipt, 80);

        Assert.Contains(narrow, line => line.Contains("T-58-80", StringComparison.Ordinal));
        Assert.Contains(narrow, line => line.Contains("230,000", StringComparison.Ordinal) || line.Contains("230٬000", StringComparison.Ordinal) || line.Contains("۲۳۰٬۰۰۰", StringComparison.Ordinal));
        Assert.Contains(wide, line => line.Contains("لباس کودک", StringComparison.Ordinal));
        Assert.True(ReceiptPrintingService.CalculatePaperHeightHundredthsInch(wide.Count) >
                    ReceiptPrintingService.CalculatePaperHeightHundredthsInch(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReceiptPrintingService.NormalizePaperWidth(76));
    }

    [Fact]
    public void Thermal_printer_configuration_round_trips_through_versioned_store_settings()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var service = new StoreSettingsService(database);
            var settings = StoreSettingsService.Defaults with
            {
                ReceiptPrinterName = "TIYA Thermal",
                ReceiptPaperWidthMm = 58
            };

            service.Save(settings, manager, 0);
            var loaded = service.Load();

            Assert.Equal("TIYA Thermal", loaded.ReceiptPrinterName);
            Assert.Equal(58, loaded.ReceiptPaperWidthMm);
            Assert.Equal(2, loaded.SchemaVersion);
            Assert.Equal(1, loaded.Revision);
        });
    }

    [Fact]
    public void Card_transfer_method_is_seeded_and_manager_report_lists_card_transfer_sales_separately()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fa-IR");

            WithDatabase(database =>
            {
                var (_, customerId, shiftId) = CreateContext(database);
                var seller = LoadSession(database, "qa-stage61");
                var manager = LoadSession(database, "qa-manager");
                var variant = LoadVariant(database, 1);
                var invoice = new SalesService(database).CommitSale(
                    [new CartLine { Variant = variant }], 0,
                    [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                    "stage61-card-transfer-report", customerId, shiftId, seller.Username);

                var reports = new ReportsService(database);
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var row = Assert.Single(reports.GetCardTransferSales(today, today, manager));
                Assert.Equal(invoice, row.InvoiceNumber);
                Assert.Equal(seller.Username, row.Seller);
                Assert.Equal(variant.SalePriceToman, row.AmountToman);
                Assert.Equal("card_transfer", Assert.Single(new PaymentMethodService(database).GetAll(), x => x.MethodId == "card_transfer").MethodId);
                Assert.Throws<UnauthorizedAccessException>(() => reports.GetCardTransferSales(today, today, seller));
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Card_transfer_report_is_empty_for_other_payment_methods_and_respects_date_range()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-card-terminal-not-transfer", customerId, shiftId, seller.Username);

            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            Assert.Empty(reports.GetCardTransferSales(today, today, manager));
            Assert.Throws<ArgumentException>(() => reports.GetCardTransferSales(today, today.AddDays(-1), manager));
        });
    }



    [Fact]
    public void Payment_allocation_contract_contains_no_cardholder_or_card_number_field()
    {
        var propertyNames = typeof(PaymentAllocation).GetProperties()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "AmountToman", "Method", "MethodId" }, propertyNames);
    }

    [Fact]
    public void Payment_dialog_has_no_card_number_input_control_or_backing_field()
    {
        var memberNames = typeof(PaymentWindow)
            .GetFields(System.Reflection.BindingFlags.Instance |
                       System.Reflection.BindingFlags.Public |
                       System.Reflection.BindingFlags.NonPublic)
            .Select(field => field.Name)
            .Concat(typeof(PaymentWindow).GetProperties().Select(property => property.Name))
            .ToArray();

        Assert.DoesNotContain(memberNames, name =>
            name.Contains("cardnumber", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("card_number", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("شمارهکارت", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Sales_payment_and_cancellation_schema_has_no_dedicated_card_number_column()
    {
        WithDatabase(database =>
        {
            using var connection = database.OpenConnection();
            foreach (var table in new[] { "sales", "sale_payments", "audit_log" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA table_info(" + table + ")";
                using var reader = command.ExecuteReader();
                var columns = new List<string>();
                while (reader.Read()) columns.Add(reader.GetString(1));

                Assert.DoesNotContain(columns, name =>
                    name.Contains("card", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("pan", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("شمارهکارت", StringComparison.OrdinalIgnoreCase));
            }
        });
    }

    [Fact]
    public void New_card_transfer_sale_has_no_payment_reference_column_or_card_details()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-card-transfer-no-reference", customerId, shiftId, seller.Username);

            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM pragma_table_info('sale_payments') WHERE name='reference';"));
            var details = ScalarText(database,
                "SELECT details_json FROM audit_log WHERE action='sale.created' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" +
                invoice + "')");
            Assert.DoesNotContain("reference", details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cardnumber", details, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Cancelling_card_transfer_has_no_payment_reference_column_and_audit_payload_is_card_free()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var invoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-cancel-card-transfer-no-reference", customerId, shiftId, seller.Username);

            Assert.Equal(invoice, sales.CancelInvoice(invoice, seller, "لغو طبق درخواست مشتری"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM pragma_table_info('sale_payments') WHERE name='reference';"));

            var details = ScalarText(database,
                "SELECT details_json FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" +
                invoice + "')");
            using var document = System.Text.Json.JsonDocument.Parse(details!);
            var keys = document.RootElement.EnumerateObject().Select(property => property.Name)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "invoice", "reason", "restoredLines", "reversedCustomerDebtToman" }, keys);
            Assert.DoesNotContain("card", details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("reference", details, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Payment_schema_migration_removes_legacy_reference_and_preserves_current_payment_data()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-payment-reference-migration-current", customerId, shiftId, seller.Username);
            var saleId = Scalar(database, "SELECT id FROM sales WHERE invoice_number='" + invoice + "';");
            Execute(database, $"""
                DROP TABLE sale_payments;
                CREATE TABLE sale_payments (
                    id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL REFERENCES sales(id) ON DELETE RESTRICT,
                    method_id TEXT, method TEXT NOT NULL, amount_toman INTEGER NOT NULL,
                    status TEXT NOT NULL DEFAULT 'ثبت_دستی', reference TEXT,
                    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                INSERT INTO sale_payments(id,sale_id,method_id,method,amount_toman,status,reference)
                VALUES(901, {saleId},'card_transfer','کارت‌به‌کارت',12345,'ثبت_شده','legacy-reference-must-be-discarded');
                """);

            database.Initialize();

            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM pragma_table_info('sale_payments') WHERE name='reference';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM sale_payments WHERE id=901 AND method_id='card_transfer' AND amount_toman=12345 AND status='ثبت_شده';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sale_payments_v3';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM pragma_table_info('supplier_payments') WHERE name='reference';"));
        });
    }

    [Fact]
    public void Payment_schema_migration_upgrades_legacy_rows_without_method_id_and_discards_reference()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                "stage61-payment-reference-migration-legacy", customerId, shiftId, seller.Username);
            var saleId = Scalar(database, "SELECT id FROM sales WHERE invoice_number='" + invoice + "';");
            Execute(database, $"""
                DROP TABLE sale_payments;
                CREATE TABLE sale_payments (
                    id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL REFERENCES sales(id) ON DELETE RESTRICT,
                    method TEXT NOT NULL, amount_toman INTEGER NOT NULL,
                    status TEXT NOT NULL DEFAULT 'ثبت_دستی', reference TEXT,
                    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                INSERT INTO sale_payments(id,sale_id,method,amount_toman,status,reference)
                VALUES(902, {saleId},'نقدی',23456,'ثبت_شده','legacy-reference-must-be-discarded');
                """);

            database.Initialize();

            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM pragma_table_info('sale_payments') WHERE name='reference';"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM sale_payments WHERE id=902 AND method_id='cash' AND method='نقدی' AND amount_toman=23456 AND status='ثبت_شده';"));
            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='sale_payments_v3';"));
        });
    }

    [Fact]
    public void Seller_can_cancel_sale_atomically_restore_stock_reverse_credit_and_exclude_it_from_reports()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var initialStock = variant.StockQuantity;
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant, Quantity = 2 }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman * 2, "store_credit")],
                "stage61-cancel-credit-sale", customerId, shiftId, seller.Username);

            var sales = new SalesService(database);
            Assert.Equal(invoice, sales.CancelInvoice(invoice, seller, "مشتری از خرید منصرف شد"));

            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "';"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL AND cancelled_by='qa-stage61' AND cancellation_reason='مشتری از خرید منصرف شد';"));
            Assert.Equal(initialStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(2L, Scalar(database, "SELECT SUM(quantity_delta) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "') AND movement_type='sale_cancelled';"));
            Assert.Equal(0L, Scalar(database, "SELECT SUM(CASE WHEN entry_type='debt' THEN amount_toman WHEN entry_type='payment' THEN -amount_toman ELSE 0 END) FROM customer_ledger WHERE customer_id=" + customerId + ";"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "') AND actor='qa-stage61';"));

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var reports = new ReportsService(database);
            var summary = reports.GetSummary(today, today, manager);
            Assert.Empty(reports.GetPaymentBreakdown(today, today, manager));
            Assert.Equal(0, summary.SalesCount);
            Assert.Equal(0, summary.NetSales);
            Assert.Equal(0, summary.Credit);
            Assert.Throws<InvalidOperationException>(() => sales.CancelInvoice(invoice, seller, "لغو تکراری"));
        });
    }

    [Fact]
    public void Cancelling_mixed_payment_invoice_preserves_original_payments_reverses_only_store_credit_and_excludes_all_cancelled_amounts_from_reports()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman > 5);
            var initialStock = variant.StockQuantity;
            const long storeCredit = 3;
            const long cardTransfer = 2;
            var cash = variant.SalePriceToman - storeCredit - cardTransfer;
            var sales = new SalesService(database);

            var cancelledInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [
                    new PaymentAllocation("نقدی", cash, "cash"),
                    new PaymentAllocation("کارت‌به‌کارت", cardTransfer, "card_transfer"),
                    new PaymentAllocation("نسیه", storeCredit, "store_credit")
                ],
                "stage61-cancel-mixed-payment", customerId, shiftId, seller.Username);

            var activeInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-active-card-transfer-after-mixed-cancel", customerId, shiftId, seller.Username);

            Assert.Equal(cancelledInvoice, sales.CancelInvoice(
                cancelledInvoice, seller, "لغو فاکتور با پرداخت ترکیبی"));

            var cancelledSaleId = Scalar(database,
                "SELECT id FROM sales WHERE invoice_number='" + cancelledInvoice + "';");
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM sales WHERE id=" + cancelledSaleId +
                " AND cancelled_at IS NOT NULL AND cancellation_reason='لغو فاکتور با پرداخت ترکیبی';"));
            Assert.Equal(3L, Scalar(database,
                "SELECT COUNT(*) FROM sale_payments WHERE sale_id=" + cancelledSaleId + ";"));
            Assert.Equal(variant.SalePriceToman, Scalar(database,
                "SELECT SUM(amount_toman) FROM sale_payments WHERE sale_id=" + cancelledSaleId + ";"));
            Assert.Equal(cash, Scalar(database,
                "SELECT amount_toman FROM sale_payments WHERE sale_id=" + cancelledSaleId + " AND method_id='cash';"));
            Assert.Equal(cardTransfer, Scalar(database,
                "SELECT amount_toman FROM sale_payments WHERE sale_id=" + cancelledSaleId + " AND method_id='card_transfer';"));
            Assert.Equal(storeCredit, Scalar(database,
                "SELECT amount_toman FROM sale_payments WHERE sale_id=" + cancelledSaleId + " AND method_id='store_credit';"));

            Assert.Equal(storeCredit, Scalar(database,
                "SELECT COALESCE(SUM(CASE WHEN entry_type='debt' THEN amount_toman ELSE 0 END),0) " +
                "FROM customer_ledger WHERE sale_id=" + cancelledSaleId + ";"));
            Assert.Equal(storeCredit, Scalar(database,
                "SELECT COALESCE(SUM(CASE WHEN entry_type='payment' THEN amount_toman ELSE 0 END),0) " +
                "FROM customer_ledger WHERE sale_id=" + cancelledSaleId + ";"));
            Assert.Equal(initialStock - 1L, Scalar(database,
                "SELECT stock_quantity FROM variants WHERE id=" + variant.Id + ";"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id='" +
                cancelledSaleId + "' AND actor='" + seller.Username + "';"));

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var breakdown = Assert.Single(new ReportsService(database).GetPaymentBreakdown(today, today, manager));
            Assert.Equal("card_transfer", breakdown.MethodId);
            Assert.Equal(variant.SalePriceToman, breakdown.Amount);

            var cardTransfers = Assert.Single(new ReportsService(database).GetCardTransferSales(today, today, manager));
            Assert.Equal(activeInvoice, cardTransfers.InvoiceNumber);
            Assert.Equal(variant.SalePriceToman, cardTransfers.AmountToman);
        });
    }

    [Fact]
    public void Cancellation_rolls_back_status_stock_movements_customer_ledger_and_audit_when_audit_insert_fails()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نسیه", variant.SalePriceToman, "store_credit")],
                "stage61-cancel-audit-rollback", customerId, shiftId, seller.Username);
            var stockAfterSale = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            var ledgerBefore = Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');");
            var movementsBefore = Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');");
            Execute(database, """
                CREATE TRIGGER reject_sale_cancellation_audit
                BEFORE INSERT ON audit_log
                WHEN NEW.action='sale.cancelled'
                BEGIN
                    SELECT RAISE(ABORT, 'cancellation audit unavailable');
                END;
                """);

            Assert.Throws<SqliteException>(() => new SalesService(database).CancelInvoice(invoice, seller, "تست برگشت تراکنش"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(stockAfterSale, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(ledgerBefore, Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(movementsBefore, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled';"));
        });
    }

    [Fact]
    public void Cancellation_rejects_missing_reason_forged_or_inactive_session_and_unknown_invoice_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var sales = new SalesService(database);
            Assert.Throws<ArgumentException>(() => sales.CancelInvoice("unknown", seller, " "));
            Assert.Throws<UnauthorizedAccessException>(() => sales.CancelInvoice("unknown", seller with { Role = "manager" }, "reason"));
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-stage61';");
            Assert.Throws<UnauthorizedAccessException>(() => sales.CancelInvoice("unknown", seller, "reason"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled';"));
        });
    }

    [Fact]
    public void Cancelled_card_transfer_invoice_is_removed_from_manager_card_transfer_report()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-cancel-card-transfer", customerId, shiftId, seller.Username);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var reports = new ReportsService(database);
            Assert.Single(reports.GetCardTransferSales(today, today, manager));
            new SalesService(database).CancelInvoice(invoice, seller, "ثبت اشتباه");
            Assert.Empty(reports.GetCardTransferSales(today, today, manager));
        });
    }


    [Fact]
    public void Cancellation_stock_overflow_rejects_entire_transaction_without_partial_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant, Quantity = 2 }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman * 2, "card")],
                "stage61-cancel-stock-overflow", customerId, shiftId, seller.Username);

            Execute(database, "UPDATE variants SET stock_quantity=2147483646 WHERE id=1;");

            Assert.Throws<InvalidOperationException>(() =>
                new SalesService(database).CancelInvoice(invoice, seller, "آزمون سرریز موجودی"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(2147483646L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled';"));
        });
    }

    [Fact]
    public void Cancelled_sale_is_excluded_from_shift_totals_and_top_products_but_active_sale_remains()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var cancelledInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-cancel-report-first", customerId, shiftId, seller.Username);
            sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-cancel-report-second", customerId, shiftId, seller.Username);

            sales.CancelInvoice(cancelledInvoice, seller, "فاکتور آزمایشی");

            var snapshot = Assert.IsType<ShiftSnapshot>(new ShiftService(database).GetSnapshot(shiftId, seller));
            Assert.Equal(variant.SalePriceToman, snapshot.CardSales);
            Assert.Equal(0, snapshot.CashSales);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var top = Assert.Single(new ReportsService(database).GetTopProducts(today, today, manager));
            Assert.Equal(1, top.Quantity);
            Assert.Equal(variant.SalePriceToman, top.NetRevenue);
        });
    }

    [Fact]
    public void Legacy_database_migration_adds_cancellation_columns_and_preserves_existing_sales()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-legacy-sales-{Guid.NewGuid():N}.db");
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE sales (
                        id INTEGER PRIMARY KEY,
                        operation_key TEXT NOT NULL UNIQUE,
                        invoice_number TEXT NOT NULL UNIQUE,
                        subtotal_toman INTEGER NOT NULL,
                        discount_toman INTEGER NOT NULL,
                        total_toman INTEGER NOT NULL,
                        payment_method TEXT NOT NULL,
                        received_toman INTEGER NOT NULL DEFAULT 0,
                        created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        created_by TEXT NOT NULL DEFAULT 'local-operator'
                    );
                    INSERT INTO sales(operation_key,invoice_number,subtotal_toman,discount_toman,total_toman,
                        payment_method,received_toman,created_by)
                    VALUES('legacy-operation-61','LEGACY-61-001',125000,5000,120000,'کارتخوان',120000,'legacy-seller');
                    """;
                command.ExecuteNonQuery();
            }

            var database = new PosDatabase(path);
            database.Initialize();

            using var db = database.OpenConnection();
            using var columns = db.CreateCommand();
            columns.CommandText = "PRAGMA table_info(sales)";
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = columns.ExecuteReader())
                while (reader.Read()) names.Add(reader.GetString(1));

            Assert.Contains("cancelled_at", names);
            Assert.Contains("cancelled_by", names);
            Assert.Contains("cancellation_reason", names);
            using var preserved = db.CreateCommand();
            preserved.CommandText = "SELECT invoice_number,operation_key,total_toman,cancelled_at FROM sales WHERE id=1";
            using var row = preserved.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal("LEGACY-61-001", row.GetString(0));
            Assert.Equal("legacy-operation-61", row.GetString(1));
            Assert.Equal(120000, row.GetInt64(2));
            Assert.True(row.IsDBNull(3));
        }
        finally
        {
            // Microsoft.Data.Sqlite pools connections by connection string. Clear this
            // database's idle pooled handle before deleting the temporary database files.
            var poolConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();
            using (var poolConnection = new SqliteConnection(poolConnectionString))
                SqliteConnection.ClearPool(poolConnection);

            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var candidate = path + suffix;
                if (File.Exists(candidate)) File.Delete(candidate);
            }
        }
    }


    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Concurrent_cancellation_attempts_restore_stock_and_write_audit_exactly_once(int concurrentAttempts)
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var initialStock = variant.StockQuantity;
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant, Quantity = 2 }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman * 2, "card")],
                "stage61-concurrent-cancel-" + concurrentAttempts, customerId, shiftId, seller.Username);

            using var startGate = new Barrier(concurrentAttempts);
            var attempts = Enumerable.Range(0, concurrentAttempts)
                .Select(index => Task.Run(() =>
                {
                    if (!startGate.SignalAndWait(TimeSpan.FromSeconds(15)))
                        return (Succeeded: false, Error: (Exception?)new TimeoutException("Concurrent cancellation start gate timed out."));
                    try
                    {
                        var result = new SalesService(database).CancelInvoice(invoice, seller, "لغو هم‌زمان برای آزمون");
                        return (Succeeded: true, Error: (Exception?)null);
                    }
                    catch (Exception error)
                    {
                        return (Succeeded: false, Error: error);
                    }
                }))
                .ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, x => x.Succeeded);
            Assert.Equal(concurrentAttempts - 1, outcomes.Count(x => !x.Succeeded));
            Assert.DoesNotContain(outcomes, x => x.Error is TimeoutException);

            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM sales WHERE invoice_number='" + invoice + "' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(initialStock, Scalar(database,
                "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(2L, Scalar(database,
                "SELECT SUM(quantity_delta) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(1L, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
        });
    }


    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Concurrent_distinct_invoice_cancellations_preserve_all_shared_variant_stock_returns(int concurrentInvoices)
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var initialStock = variant.StockQuantity;
            var operationPrefix = "stage61-distinct-concurrent-cancel-" + concurrentInvoices + "-";
            var invoices = Enumerable.Range(0, concurrentInvoices)
                .Select(index => new SalesService(database).CommitSale(
                    [new CartLine { Variant = variant, Quantity = 1 }],
                    0,
                    [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                    operationPrefix + index,
                    customerId,
                    shiftId,
                    seller.Username))
                .ToArray();

            using var startGate = new Barrier(concurrentInvoices);
            var attempts = invoices.Select(invoice => Task.Run(() =>
            {
                if (!startGate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Concurrent cancellation start gate timed out."));
                try
                {
                    new SalesService(database).CancelInvoice(invoice, seller, "لغو هم‌زمان فاکتورهای مستقل برای آزمون");
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error)
                {
                    return (Succeeded: false, Error: error);
                }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Equal(concurrentInvoices, outcomes.Count(x => x.Succeeded));
            Assert.DoesNotContain(outcomes, x => x.Error is TimeoutException);
            Assert.All(outcomes, x => Assert.True(x.Succeeded, x.Error?.ToString()));

            Assert.Equal(concurrentInvoices, Scalar(database,
                "SELECT COUNT(*) FROM sales WHERE operation_key LIKE '" + operationPrefix + "%' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(initialStock, Scalar(database,
                "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(concurrentInvoices, Scalar(database,
                "SELECT COUNT(*) FROM stock_movements sm JOIN sales s ON s.id=sm.reference_id WHERE sm.movement_type='sale_cancelled' AND sm.reference_type='sale' AND s.operation_key LIKE '" + operationPrefix + "%';"));
            Assert.Equal(concurrentInvoices, Scalar(database,
                "SELECT COALESCE(SUM(sm.quantity_delta),0) FROM stock_movements sm JOIN sales s ON s.id=sm.reference_id WHERE sm.movement_type='sale_cancelled' AND sm.reference_type='sale' AND s.operation_key LIKE '" + operationPrefix + "%';"));
            Assert.Equal(concurrentInvoices, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id IN (SELECT CAST(id AS TEXT) FROM sales WHERE operation_key LIKE '" + operationPrefix + "%');"));
        });
    }


    [Fact]
    public void Cancelling_an_already_cancelled_invoice_is_rejected_without_duplicate_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-cancel-duplicate-attempt", customerId, shiftId, seller.Username);

            var sales = new SalesService(database);
            Assert.Equal(invoice, sales.CancelInvoice(invoice, seller, "لغو اولیه"));
            var stockAfterFirstCancellation = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            var movementsAfterFirstCancellation = Scalar(database,
                "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');");
            var auditAfterFirstCancellation = Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT CAST(id AS TEXT) FROM sales WHERE invoice_number='" + invoice + "');");

            Assert.Throws<InvalidOperationException>(() => sales.CancelInvoice(invoice, seller, "تلاش لغو مجدد"));

            Assert.Equal(stockAfterFirstCancellation, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(movementsAfterFirstCancellation, Scalar(database,
                "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled' AND reference_type='sale' AND reference_id=(SELECT id FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal(auditAfterFirstCancellation, Scalar(database,
                "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled' AND entity_id=(SELECT CAST(id AS TEXT) FROM sales WHERE invoice_number='" + invoice + "');"));
            Assert.Equal("لغو اولیه", ScalarText(database,
                "SELECT cancellation_reason FROM sales WHERE invoice_number='" + invoice + "';"));
        });
    }

    [Fact]
    public void Cancellation_reason_accepts_exactly_500_characters_and_rejects_501_without_side_effects()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);
            var maximumReason = new string('ر', 500);
            var maximumInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-cancel-reason-max", customerId, shiftId, seller.Username);

            Assert.Equal(maximumInvoice, sales.CancelInvoice(maximumInvoice, seller, maximumReason));
            Assert.Equal(maximumReason, ScalarText(database,
                "SELECT cancellation_reason FROM sales WHERE invoice_number='" + maximumInvoice + "';"));

            var overLimitInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-cancel-reason-over-limit", customerId, shiftId, seller.Username);
            var stockBeforeRejectedCancellation = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;");
            var auditBeforeRejectedCancellation = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled';");
            var movementBeforeRejectedCancellation = Scalar(database,
                "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled';");

            Assert.Throws<ArgumentException>(() =>
                sales.CancelInvoice(overLimitInvoice, seller, new string('ر', 501)));

            Assert.Equal(0L, Scalar(database,
                "SELECT COUNT(*) FROM sales WHERE invoice_number='" + overLimitInvoice + "' AND cancelled_at IS NOT NULL;"));
            Assert.Equal(stockBeforeRejectedCancellation, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1;"));
            Assert.Equal(auditBeforeRejectedCancellation, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='sale.cancelled';"));
            Assert.Equal(movementBeforeRejectedCancellation, Scalar(database,
                "SELECT COUNT(*) FROM stock_movements WHERE movement_type='sale_cancelled';"));
        });
    }

    [Fact]
    public void Cancellation_preserves_original_invoice_line_and_payment_records_for_history()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant, Quantity = 2 }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman * 2, "card_transfer")],
                "stage61-cancel-preserve-original-records", customerId, shiftId, seller.Username);
            var saleId = Scalar(database, "SELECT id FROM sales WHERE invoice_number='" + invoice + "';");

            var originalHeader = ScalarText(database,
                "SELECT operation_key||'|'||invoice_number||'|'||subtotal_toman||'|'||discount_toman||'|'||total_toman||'|'||payment_method||'|'||received_toman||'|'||created_by " +
                "FROM sales WHERE id=" + saleId + ";");
            var originalLines = ScalarText(database,
                "SELECT group_concat(product_name_snapshot||'|'||barcode_snapshot||'|'||COALESCE(size_snapshot,'')||'|'||COALESCE(color_snapshot,'')||'|'||quantity||'|'||unit_price_toman||'|'||line_total_toman, ';') " +
                "FROM (SELECT * FROM sale_lines WHERE sale_id=" + saleId + " ORDER BY id);");
            var originalPayments = ScalarText(database,
                "SELECT group_concat(method_id||'|'||method||'|'||amount_toman||'|'||status, ';') " +
                "FROM (SELECT * FROM sale_payments WHERE sale_id=" + saleId + " ORDER BY id);");

            new SalesService(database).CancelInvoice(invoice, seller, "ثبت اشتباه؛ حفظ سابقه فاکتور");

            Assert.Equal(originalHeader, ScalarText(database,
                "SELECT operation_key||'|'||invoice_number||'|'||subtotal_toman||'|'||discount_toman||'|'||total_toman||'|'||payment_method||'|'||received_toman||'|'||created_by " +
                "FROM sales WHERE id=" + saleId + ";"));
            Assert.Equal(originalLines, ScalarText(database,
                "SELECT group_concat(product_name_snapshot||'|'||barcode_snapshot||'|'||COALESCE(size_snapshot,'')||'|'||COALESCE(color_snapshot,'')||'|'||quantity||'|'||unit_price_toman||'|'||line_total_toman, ';') " +
                "FROM (SELECT * FROM sale_lines WHERE sale_id=" + saleId + " ORDER BY id);"));
            Assert.Equal(originalPayments, ScalarText(database,
                "SELECT group_concat(method_id||'|'||method||'|'||amount_toman||'|'||status, ';') " +
                "FROM (SELECT * FROM sale_payments WHERE sale_id=" + saleId + " ORDER BY id);"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM sales WHERE id=" + saleId + " AND cancelled_at IS NOT NULL;"));
            Assert.Equal(invoice, ScalarText(database, "SELECT invoice_number FROM sales WHERE id=" + saleId + ";"));
        });
    }



    [Fact]
    public void Legacy_payment_rows_without_method_ids_keep_cash_card_and_transfer_breakdown_distinct()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);

            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("نقدی", variant.SalePriceToman, "cash")],
                "stage61-legacy-report-cash", customerId, shiftId, seller.Username);
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "card")],
                "stage61-legacy-report-card", customerId, shiftId, seller.Username);
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-legacy-report-transfer", customerId, shiftId, seller.Username);

            Execute(database, """
                UPDATE sale_payments SET method_id=NULL
                WHERE sale_id IN (
                    SELECT id FROM sales WHERE operation_key IN (
                        'stage61-legacy-report-cash',
                        'stage61-legacy-report-card',
                        'stage61-legacy-report-transfer'
                    )
                );
                """);

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var reports = new ReportsService(database);
            var summary = reports.GetSummary(today, today, manager);
            Assert.Equal(variant.SalePriceToman, summary.Cash);
            Assert.Equal(variant.SalePriceToman, summary.Card);

            var breakdown = reports.GetPaymentBreakdown(today, today, manager);
            Assert.Equal(3, breakdown.Count);
            Assert.Contains(breakdown, row => row.MethodId == "legacy:نقدی"
                && row.MethodGroup == "cash" && row.Amount == variant.SalePriceToman);
            Assert.Contains(breakdown, row => row.MethodId == "legacy:کارتخوان"
                && row.MethodGroup == "card" && row.Amount == variant.SalePriceToman);
            Assert.Contains(breakdown, row => row.MethodId == "legacy:کارت‌به‌کارت"
                && row.MethodGroup == "other" && row.Amount == variant.SalePriceToman);
        });
    }

    [Fact]
    public void Card_transfer_report_matches_legacy_rows_but_does_not_override_a_stable_payment_method_id()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);

            var legacyTransfer = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-legacy-transfer-report", customerId, shiftId, seller.Username);
            sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارتخوان", variant.SalePriceToman, "cash")],
                "stage61-stable-cash-with-conflicting-legacy-title", customerId, shiftId, seller.Username);

            Execute(database, """
                UPDATE sale_payments SET method_id=NULL,method='کارت‌به‌کارت'
                WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-legacy-transfer-report');
                UPDATE sale_payments SET method='کارت‌به‌کارت'
                WHERE sale_id=(SELECT id FROM sales WHERE operation_key='stage61-stable-cash-with-conflicting-legacy-title');
                """);

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var rows = new ReportsService(database).GetCardTransferSales(today, today, manager);
            var row = Assert.Single(rows);
            Assert.Equal(legacyTransfer, row.InvoiceNumber);
            Assert.Equal(variant.SalePriceToman, row.AmountToman);
        });
    }

    [Fact]
    public void Cancelled_legacy_card_transfer_is_excluded_while_active_legacy_transfer_remains_reported()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);

            var cancelledInvoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-cancelled-legacy-transfer", customerId, shiftId, seller.Username);
            var activeInvoice = sales.CommitSale([new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-active-legacy-transfer", customerId, shiftId, seller.Username);

            Execute(database, """
                UPDATE sale_payments SET method_id=NULL
                WHERE sale_id IN (
                    SELECT id FROM sales WHERE operation_key IN (
                        'stage61-cancelled-legacy-transfer',
                        'stage61-active-legacy-transfer'
                    )
                );
                """);
            Assert.Equal(cancelledInvoice, sales.CancelInvoice(
                cancelledInvoice, seller, "آزمون سازگاری گزارش کارت‌به‌کارت قدیمی"));

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var rows = new ReportsService(database).GetCardTransferSales(today, today, manager);
            var row = Assert.Single(rows);
            Assert.Equal(activeInvoice, row.InvoiceNumber);
            Assert.Equal(variant.SalePriceToman, row.AmountToman);
        });
    }

    [Fact]
    public void Card_transfer_report_requires_a_persisted_active_manager_and_rejects_forged_sessions()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-card-transfer-manager-auth", customerId, shiftId, seller.Username);

            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            Assert.Single(reports.GetCardTransferSales(today, today, manager));

            Assert.Throws<UnauthorizedAccessException>(() =>
                reports.GetCardTransferSales(today, today, seller));
            Assert.Throws<UnauthorizedAccessException>(() =>
                reports.GetCardTransferSales(today, today, seller with { Role = "manager" }));
            Assert.Throws<UnauthorizedAccessException>(() =>
                reports.GetCardTransferSales(today, today, manager with { UserId = manager.UserId + 1000 }));
            Assert.Throws<UnauthorizedAccessException>(() =>
                reports.GetCardTransferSales(today, today, manager with { Username = "forged-manager" }));

            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            Assert.Throws<UnauthorizedAccessException>(() =>
                reports.GetCardTransferSales(today, today, manager));
        });
    }

    [Fact]
    public void Card_transfer_report_returns_only_transfer_allocations_for_inclusive_date_range_and_rejects_reversed_dates()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            Assert.True(variant.SalePriceToman >= 3);
            var transferOnFirstDay = variant.SalePriceToman / 3;
            var cardOnFirstDay = variant.SalePriceToman - transferOnFirstDay;
            var transferOnSecondDay = variant.SalePriceToman / 2;
            var cardOnSecondDay = variant.SalePriceToman - transferOnSecondDay;
            var sales = new SalesService(database);

            var firstInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [
                    new PaymentAllocation("کارت‌به‌کارت", transferOnFirstDay, "card_transfer"),
                    new PaymentAllocation("کارتخوان", cardOnFirstDay, "card")
                ],
                "stage61-card-transfer-mixed-first-day", customerId, shiftId, seller.Username);
            var secondInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [
                    new PaymentAllocation("کارت‌به‌کارت", transferOnSecondDay, "card_transfer"),
                    new PaymentAllocation("کارتخوان", cardOnSecondDay, "card")
                ],
                "stage61-card-transfer-mixed-second-day", customerId, shiftId, seller.Username);

            Execute(database, $"UPDATE sales SET created_at='2026-01-15 12:00:00' WHERE invoice_number='{firstInvoice}'; UPDATE sales SET created_at='2026-01-16 12:00:00' WHERE invoice_number='{secondInvoice}';");

            var reports = new ReportsService(database);
            var firstDay = new DateOnly(2026, 1, 15);
            var secondDay = new DateOnly(2026, 1, 16);
            var firstDayRows = reports.GetCardTransferSales(firstDay, firstDay, manager);
            var firstDayRow = Assert.Single(firstDayRows);
            Assert.Equal(firstInvoice, firstDayRow.InvoiceNumber);
            Assert.Equal(transferOnFirstDay, firstDayRow.AmountToman);

            var bothDaysRows = reports.GetCardTransferSales(firstDay, secondDay, manager);
            Assert.Equal(2, bothDaysRows.Count);
            Assert.Contains(bothDaysRows, row => row.InvoiceNumber == firstInvoice
                && row.AmountToman == transferOnFirstDay);
            Assert.Contains(bothDaysRows, row => row.InvoiceNumber == secondInvoice
                && row.AmountToman == transferOnSecondDay);
            Assert.Throws<ArgumentException>(() =>
                reports.GetCardTransferSales(secondDay, firstDay, manager));
        });
    }

    [Fact]
    public void Card_transfer_report_preserves_multiple_persisted_transfer_allocations_for_one_invoice()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var invoice = new SalesService(database).CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-card-transfer-multiple-persisted-allocations", customerId, shiftId, seller.Username);
            var saleId = Scalar(database,
                "SELECT id FROM sales WHERE invoice_number='" + invoice + "';");

            // Seed a second persisted transfer allocation to exercise report behavior for
            // historical/imported data; normal sale entry rejects duplicate method IDs.
            Execute(database,
                "INSERT INTO sale_payments(sale_id,method_id,method,amount_toman,status) VALUES (" +
                saleId + ",'card_transfer','کارت‌به‌کارت',123,'ثبت_شده');");

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var rows = new ReportsService(database).GetCardTransferSales(today, today, manager);

            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Equal(invoice, row.InvoiceNumber));
            Assert.Equal(new long[] { variant.SalePriceToman, 123L },
                rows.Select(row => row.AmountToman).ToArray());
        });
    }

    [Fact]
    public void Card_transfer_report_orders_equal_timestamp_sales_by_descending_persisted_sale_id()
    {
        WithDatabase(database =>
        {
            var (_, customerId, shiftId) = CreateContext(database);
            var seller = LoadSession(database, "qa-stage61");
            var manager = LoadSession(database, "qa-manager");
            var variant = LoadVariant(database, 1);
            var sales = new SalesService(database);

            var firstInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-card-transfer-equal-time-first", customerId, shiftId, seller.Username);
            var secondInvoice = sales.CommitSale(
                [new CartLine { Variant = variant }], 0,
                [new PaymentAllocation("کارت‌به‌کارت", variant.SalePriceToman, "card_transfer")],
                "stage61-card-transfer-equal-time-second", customerId, shiftId, seller.Username);

            Execute(database,
                "UPDATE sales SET created_at='2026-01-17 12:00:00' " +
                "WHERE invoice_number IN ('" + firstInvoice + "','" + secondInvoice + "');");

            var rows = new ReportsService(database).GetCardTransferSales(
                new DateOnly(2026, 1, 17), new DateOnly(2026, 1, 17), manager);

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] { secondInvoice, firstInvoice },
                rows.Select(row => row.InvoiceNumber).ToArray());
        });
    }

    [Fact]
    public void Top_product_and_expense_reports_reject_reversed_date_ranges()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var reports = new ReportsService(database);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var tomorrow = today.AddDays(1);

            Assert.Throws<ArgumentException>(() => reports.GetTopProducts(tomorrow, today, manager));
            Assert.Throws<ArgumentException>(() => reports.GetExpenses(tomorrow, today, manager));
        });
    }

    [Fact]
    public void Add_expense_rolls_back_expense_when_audit_insert_fails_and_rejects_revoked_manager_without_side_effects()
    {
        WithDatabase(database =>
        {
            CreateContext(database);
            var manager = LoadSession(database, "qa-manager");
            var reports = new ReportsService(database);
            Execute(database, "CREATE TRIGGER reject_expense_audit BEFORE INSERT ON audit_log WHEN NEW.action='expense.created' BEGIN SELECT RAISE(ABORT,'audit failure'); END");
            Assert.Throws<SqliteException>(() => reports.AddExpense(manager, "هزینه تست", 500, "نقدی", "آزمون rollback"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM expenses WHERE category='هزینه تست';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='expense.created';"));
            Execute(database, "DROP TRIGGER reject_expense_audit; UPDATE app_users SET is_active=0 WHERE username='qa-manager';");
            Assert.Throws<UnauthorizedAccessException>(() => reports.AddExpense(manager, "هزینه مدیر غیرفعال", 700, "نقدی", "نباید ثبت شود"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM expenses WHERE category='هزینه مدیر غیرفعال';"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='expense.created';"));
        });
    }

}
