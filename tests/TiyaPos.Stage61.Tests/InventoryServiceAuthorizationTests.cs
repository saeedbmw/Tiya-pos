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
    public void Stock_alert_report_includes_zero_stock_below_minimum_and_defective_and_calculates_replenishment()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET stock_quantity=2,min_stock_quantity=5,defective_quantity=1 WHERE id=1");
            Execute(database, "UPDATE variants SET stock_quantity=0,min_stock_quantity=0,defective_quantity=0 WHERE id=2");
            var rows = new InventoryService(database, manager).GetStockAlerts();
            var belowMinimum = Assert.Single(rows, row => row.VariantId == 1);
            Assert.Equal(2, belowMinimum.Stock);
            Assert.Equal(5, belowMinimum.MinimumStock);
            Assert.Equal(1, belowMinimum.DefectiveStock);
            Assert.Equal(3, belowMinimum.SuggestedPurchaseQuantity);
            Assert.Contains("\u0632\u06cc\u0631\u0020\u062d\u062f\u0627\u0642\u0644", belowMinimum.StatusLabel);
            Assert.Contains("\u0645\u0639\u06cc\u0648\u0628", belowMinimum.StatusLabel);
            var zeroStock = Assert.Single(rows, row => row.VariantId == 2);
            Assert.Equal(0, zeroStock.SuggestedPurchaseQuantity);
            Assert.Contains("\u0627\u062a\u0645\u0627\u0645\u0020\u0645\u0648\u062c\u0648\u062f\u06cc", zeroStock.StatusLabel);
        });
    }

    [Fact]
    public void Seller_cannot_read_stock_alert_report()
    {
        WithDatabase((database, seller, _) =>
        {
            var service = new InventoryService(database, seller);
            Assert.Throws<UnauthorizedAccessException>(() => service.GetStockAlerts());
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


    [Fact]
    public void Demoted_manager_cannot_create_products_or_suppliers()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager'");
            var service = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => service.AddSupplier("مدیر تنزل‌یافته", null, null));
            Assert.Throws<UnauthorizedAccessException>(() => service.AddProduct("کالای مدیر تنزل‌یافته", null, "AUTH-DEMOTED-001", null, null, 1000, 500, 0, 0));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM suppliers WHERE name='مدیر تنزل‌یافته'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM products WHERE name='کالای مدیر تنزل‌یافته'"));
        });
    }

    [Fact]
    public void Demoted_manager_cannot_receive_purchase_or_change_stock()
    {
        WithDatabase((database, _, manager) =>
        {
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager'");
            var service = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => service.ReceivePurchase(null, null,
                [new PurchaseLineInput(1, 2, 1500)], null, "auth-demoted-purchase"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='auth-demoted-purchase'"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
        });
    }

    [Fact]
    public void Demoted_manager_cannot_record_supplier_payment_or_ledger_entry()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager'");
            var service = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => service.RecordSupplierPayment(1, 1000, "نقدی", null, null, null, null));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
        });
    }

    [Fact]
    public void Demoted_manager_cannot_complete_stocktake_or_change_inventory()
    {
        WithDatabase((database, _, manager) =>
        {
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE app_users SET role='seller' WHERE username='qa-manager'");
            var service = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => service.RecordStocktake(1, checked((int)before + 2), "تست مدیر تنزل‌یافته", "auth-demoted-stocktake"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='auth-demoted-stocktake'"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
        });
    }

    [Fact]
    public void Inactive_manager_cannot_move_or_dispose_defective_inventory()
    {
        WithDatabase((database, _, manager) =>
        {
            var healthyBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var defectiveBefore = Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE app_users SET is_active=0 WHERE username='qa-manager'");
            var service = new InventoryService(database, manager);
            Assert.Throws<UnauthorizedAccessException>(() => service.MoveToDefective(1, 1, "تست مدیر غیرفعال"));
            Assert.Throws<UnauthorizedAccessException>(() => service.DisposeDefective(1, 1, "تست مدیر غیرفعال"));
            Assert.Equal(healthyBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(defectiveBefore, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
        });
    }


    [Fact]
    public void Add_supplier_writes_audit_record_with_database_authenticated_actor()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddSupplier("تأمین‌کننده ممیزی", "09120000000", null);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE actor='qa-manager' AND action='supplier.created' AND entity_type='supplier' AND entity_id='{id}'"));
        });
    }

    [Fact]
    public void Add_product_writes_audit_record_for_created_variant()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            service.AddProduct("کالای ممیزی", null, "AUTH-AUDIT-PRODUCT-001", "۴۰", "آبی", 2500, 1200, 3, 1);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE actor='qa-manager' AND action='product.created' AND entity_type='variant' AND entity_id=(SELECT id FROM variants WHERE barcode='AUTH-AUDIT-PRODUCT-001')"));
        });
    }

    [Fact]
    public void Supplier_creation_rolls_back_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "CREATE TRIGGER reject_supplier_audit BEFORE INSERT ON audit_log WHEN NEW.action='supplier.created' BEGIN SELECT RAISE(ABORT,'audit failure'); END");
            var service = new InventoryService(database, manager);
            Assert.Throws<SqliteException>(() => service.AddSupplier("تأمین‌کننده بدون ممیزی", null, null));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM suppliers WHERE name='تأمین‌کننده بدون ممیزی'"));
        });
    }

    [Fact]
    public void Product_creation_and_opening_stock_roll_back_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "CREATE TRIGGER reject_product_audit BEFORE INSERT ON audit_log WHEN NEW.action='product.created' BEGIN SELECT RAISE(ABORT,'audit failure'); END");
            var service = new InventoryService(database, manager);
            Assert.Throws<SqliteException>(() => service.AddProduct("کالای بدون ممیزی", null, "AUTH-AUDIT-ROLLBACK-001", null, null, 2500, 1200, 4, 1));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM products WHERE name='کالای بدون ممیزی'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM variants WHERE barcode='AUTH-AUDIT-ROLLBACK-001'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE variant_id IN (SELECT id FROM variants WHERE barcode='AUTH-AUDIT-ROLLBACK-001')"));
        });
    }

    [Fact]
    public void Manager_session_with_mismatched_database_identity_is_rejected()
    {
        WithDatabase((database, _, manager) =>
        {
            var mismatched = manager with { Username = "qa-stage61" };
            var service = new InventoryService(database, mismatched);
            Assert.Throws<UnauthorizedAccessException>(() => service.Search());
            Assert.Throws<UnauthorizedAccessException>(() => service.AddSupplier("تأمین‌کننده جعل هویت", null, null));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM suppliers WHERE name='تأمین‌کننده جعل هویت'"));
        });
    }


    [Fact]
    public void Supplier_check_due_date_rejects_invalid_persian_date_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده تاریخ نامعتبر", null, null);

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPaymentSplit(
                supplierId, 1000, 0, "CHK-INVALID-DATE", "1405/13/01", null, null, "supplier-invalid-persian-date"));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payment_batches"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_check_due_date_normalizes_persian_digits_and_validates_calendar_date()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده تاریخ شمسی", null, null);
            service.ReceivePurchase(supplierId, "INV-PERSIAN-DATE", [new PurchaseLineInput(1, 1, 1000)],
                null, "supplier-persian-date-purchase");

            service.RecordSupplierPaymentSplit(supplierId, 1000, 0, "CHK-PERSIAN-DATE",
                "۱۴۰۵/۱۲/۲۹", null, null, "supplier-valid-persian-date");

            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='چک' AND check_due_date='1405/12/29'"));
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_split_payment_defaults_to_ninety_percent_cash_and_ten_percent_check_and_replays_atomically()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت ترکیبی", null, null);
            service.ReceivePurchase(supplierId, "INV-SPLIT-PAY-01", [new PurchaseLineInput(1, 1, 10000)], null, "split-pay-setup");
            const string key = "supplier-split-payment-stage61";
            var first = service.RecordSupplierPaymentSplit(supplierId, 10000, 90, "CHK-900", "1405/12/29", null, null, key);
            var replay = service.RecordSupplierPaymentSplit(supplierId, 10000, 90, "CHK-900", "1405/12/29", null, null, key);
            Assert.Equal(first, replay);
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='نقدی' AND amount_toman=9000"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='چک' AND amount_toman=1000 AND reference='CHK-900'"));
            Assert.Equal(2L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE supplier_id={supplierId} AND entry_type='payment'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payment_batches WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded' AND entity_id='{supplierId}'"));
        });
    }

    [Fact]
    public void Supplier_split_payment_rolls_back_cash_leg_when_check_leg_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده برگشت اتمیک پرداخت", null, null);
            service.ReceivePurchase(supplierId, "INV-SPLIT-PAY-ROLLBACK", [new PurchaseLineInput(1, 1, 10000)], null, "split-pay-rollback-setup");
            Execute(database, "CREATE TRIGGER reject_split_check BEFORE INSERT ON supplier_payments WHEN NEW.method='چک' BEGIN SELECT RAISE(ABORT,'check leg insert failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordSupplierPaymentSplit(
                supplierId, 10000, 90, "CHK-ROLLBACK", "1405/12/29", null, null, "supplier-split-rollback-stage61"));

            Assert.Equal(10000L, service.SupplierBalance(supplierId));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payment_batches"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_split_payment_all_cash_needs_no_check_details_and_rejects_changed_replay()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده نقدی کامل", null, null);
            service.ReceivePurchase(supplierId, "INV-SPLIT-PAY-02", [new PurchaseLineInput(1, 1, 5000)], null, "split-cash-setup");
            const string key = "supplier-all-cash-stage61";
            service.RecordSupplierPaymentSplit(supplierId, 5000, 100, null, null, null, null, key);
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='نقدی' AND amount_toman=5000"));
            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='چک'"));
            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPaymentSplit(supplierId, 5000, 80, "CHK-NEW", "1405/12/29", null, null, key));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payment_batches WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE supplier_id={supplierId} AND entry_type='payment'"));
        });
    }

    [Fact]
    public void Supplier_payment_replay_with_same_operation_key_does_not_duplicate_payment_or_ledger()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت تکراری", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-REPLAY-001",
                [new PurchaseLineInput(1, 2, 1000)], null, "supplier-payment-replay-setup");
            const string operationKey = "supplier-payment-replay-stage61";
            var first = service.RecordSupplierPayment(supplierId, 750, "نقدی", "REF-REPLAY", null, null,
                "پرداخت قابل بازیابی", operationKey);
            var replay = service.RecordSupplierPayment(supplierId, 750, "نقدی", "REF-REPLAY", null, null,
                "پرداخت قابل بازیابی", operationKey);

            Assert.Equal(first, replay);
            Assert.Equal(1250L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE payment_id={first} AND entry_type='payment'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded' AND entity_id='{supplierId}'"));
        });
    }

    [Fact]
    public void Supplier_payment_rejects_reused_operation_key_with_changed_payload_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت کلید متغیر", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-REPLAY-002",
                [new PurchaseLineInput(1, 2, 1000)], null, "supplier-payment-replay-changed-setup");
            const string operationKey = "supplier-payment-changed-replay-stage61";
            service.RecordSupplierPayment(supplierId, 500, "نقدی", null, null, null, null, operationKey);
            var balanceAfterFirst = service.SupplierBalance(supplierId);

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordSupplierPayment(supplierId, 600, "نقدی", null, null, null, null, operationKey));

            Assert.Equal(balanceAfterFirst, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
        });
    }

    [Fact]
    public void Supplier_payment_updates_balance_and_writes_audit_with_authenticated_actor()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت موفق", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-001",
                [new PurchaseLineInput(1, 2, 1000)], null, "supplier-payment-setup-success");

            var paymentId = service.RecordSupplierPayment(supplierId, 750, "نقدی", null, null, null, "پرداخت آزمون");
            Assert.True(paymentId > 0);
            Assert.Equal(1250L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE id={paymentId} AND supplier_id={supplierId} AND amount_toman=750 AND created_by='qa-manager'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE payment_id={paymentId} AND entry_type='payment' AND amount_toman=750 AND created_by='qa-manager'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE actor='qa-manager' AND action='supplier_payment_recorded' AND entity_type='supplier' AND entity_id='{supplierId}'"));
        });
    }

    [Fact]
    public void Supplier_payment_and_ledger_roll_back_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده خطای ممیزی", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-002",
                [new PurchaseLineInput(1, 2, 1000)], null, "supplier-payment-setup-audit-failure");
            Execute(database, "CREATE TRIGGER reject_supplier_payment_audit BEFORE INSERT ON audit_log WHEN NEW.action='supplier_payment_recorded' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordSupplierPayment(supplierId, 500, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(2000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_payment_rolls_back_when_supplier_ledger_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده خطای دفتر", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-003",
                [new PurchaseLineInput(1, 2, 1000)], null, "supplier-payment-setup-ledger-failure");
            Execute(database, "CREATE TRIGGER reject_supplier_payment_ledger BEFORE INSERT ON supplier_ledger WHEN NEW.entry_type='payment' BEGIN SELECT RAISE(ABORT,'ledger failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordSupplierPayment(supplierId, 500, "کارت‌به‌کارت", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(2000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_with_identical_payload_does_not_duplicate_stock_or_ledger()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده رسید تکراری", null, null);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            const string operationKey = "purchase-identical-replay-stage61";
            var lines = new[] { new PurchaseLineInput(1, 2, 1200) };

            var first = service.ReceivePurchase(supplierId, "INV-REPLAY-001", lines, "رسید تکرار", operationKey);
            var replay = service.ReceivePurchase(supplierId, "INV-REPLAY-001", lines, "رسید تکرار", operationKey);

            Assert.Equal(first, replay);
            Assert.Equal(stockBefore + 2, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE id={first} AND operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id={first}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase' AND reference_id={first}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE receipt_id={first} AND entry_type='purchase'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='{first}'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_reused_operation_key_with_changed_payload_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده کلید تکراری", null, null);
            const string operationKey = "purchase-changed-replay-stage61";
            service.ReceivePurchase(supplierId, "INV-REPLAY-002",
                [new PurchaseLineInput(1, 2, 900)], "رسید اصلی", operationKey);
            var stockAfterFirst = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var balanceAfterFirst = service.SupplierBalance(supplierId);

            Assert.Throws<InvalidOperationException>(() => service.ReceivePurchase(supplierId, "INV-REPLAY-002",
                [new PurchaseLineInput(1, 3, 900)], "رسید اصلی", operationKey));

            Assert.Equal(stockAfterFirst, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(balanceAfterFirst, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=(SELECT id FROM purchase_receipts WHERE operation_key='purchase-changed-replay-stage61')"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id=(SELECT CAST(id AS TEXT) FROM purchase_receipts WHERE operation_key='purchase-changed-replay-stage61')"));
        });
    }


    [Fact]
    public void Manual_stock_adjustment_rolls_back_quantity_and_movement_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "CREATE TRIGGER reject_stock_adjust_audit BEFORE INSERT ON audit_log WHEN NEW.action='stock_adjusted' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.AdjustStock(1, 3, "آزمون شکست ممیزی"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void Stocktake_rolls_back_session_counted_quantity_and_movement_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "CREATE TRIGGER reject_stocktake_audit BEFORE INSERT ON audit_log WHEN NEW.action='stocktake_completed' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordStocktake(1, checked((int)before + 4), "آزمون شکست ممیزی", "stocktake-audit-rollback-stage61"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='stocktake-audit-rollback-stage61'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='stocktake'"));
        });
    }

    [Fact]
    public void Moving_stock_to_defective_rolls_back_both_quantities_and_records_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var healthyBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var defectiveBefore = Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1");
            Execute(database, "CREATE TRIGGER reject_defective_move_audit BEFORE INSERT ON audit_log WHEN NEW.action='stock_moved_to_defective' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.MoveToDefective(1, 2, "آزمون شکست ممیزی"));

            Assert.Equal(healthyBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(defectiveBefore, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='defective_out'"));
        });
    }

    [Fact]
    public void Disposing_defective_stock_rolls_back_quantity_and_disposal_record_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            service.MoveToDefective(1, 2, "آماده‌سازی کالای معیوب");
            var defectiveBefore = Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1");
            Execute(database, "CREATE TRIGGER reject_defective_dispose_audit BEFORE INSERT ON audit_log WHEN NEW.action='defective_disposed' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.DisposeDefective(1, 1, "آزمون شکست ممیزی"));

            Assert.Equal(defectiveBefore, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM defective_movements WHERE movement_type='to_defective'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements WHERE movement_type='disposed'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='defective_disposed'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rolls_back_supplier_ledger_stock_and_receipt_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده شکست رسید", null, null);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "CREATE TRIGGER reject_purchase_audit BEFORE INSERT ON audit_log WHEN NEW.action='purchase_received' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.ReceivePurchase(supplierId, "INV-AUDIT-ROLLBACK",
                [new PurchaseLineInput(1, 3, 1400)], "آزمون شکست ممیزی", "purchase-audit-rollback-stage61"));

            Assert.Equal(stockBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-audit-rollback-stage61'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE supplier_id=" + supplierId));
        });
    }

    [Fact]
    public void Stocktake_replay_with_identical_payload_does_not_duplicate_inventory_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string operationKey = "stocktake-identical-replay-stage61";
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var first = service.RecordStocktake(1, checked((int)before + 3), "شمارش پایان روز", operationKey);
            var replay = service.RecordStocktake(1, checked((int)before + 3), "شمارش پایان روز", operationKey);

            Assert.Equal(first, replay);
            Assert.Equal(before + 3, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE id={first}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_lines WHERE session_id={first}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake' AND reference_id={first}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed' AND entity_id='1'"));
        });
    }

    [Fact]
    public void Stocktake_rejects_reused_operation_key_with_changed_count_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string operationKey = "stocktake-changed-count-stage61";
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            service.RecordStocktake(1, checked((int)before + 2), "شمارش", operationKey);
            var after = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, checked((int)before + 4), "شمارش", operationKey));

            Assert.Equal(after, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }

    [Fact]
    public void Stocktake_rejects_reused_operation_key_with_changed_variant_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            service.AddProduct("کالای دوم انبارگردانی", null, "STOCKTAKE-SECOND-001", null, null, 2000, 1000, 2, 1);
            const string operationKey = "stocktake-changed-variant-stage61";
            var firstBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            service.RecordStocktake(1, checked((int)firstBefore + 1), "شمارش", operationKey);
            var firstAfter = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var secondBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE barcode='STOCKTAKE-SECOND-001'");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(2, checked((int)secondBefore + 1), "شمارش", operationKey));

            Assert.Equal(firstAfter, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(secondBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE barcode='STOCKTAKE-SECOND-001'"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_rejects_reused_operation_key_with_changed_note_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string operationKey = "stocktake-changed-note-stage61";
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            service.RecordStocktake(1, checked((int)before + 1), "یادداشت اول", operationKey);
            var after = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, checked((int)before + 1), "یادداشت متفاوت", operationKey));

            Assert.Equal(after, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='{operationKey}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_rejects_blank_operation_key_before_writing_any_records()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, checked((int)before + 1), "شمارش بدون کلید", "  "));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }

    [Fact]
    public void Stocktake_replay_normalizes_operation_key_whitespace()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var first = service.RecordStocktake(1, checked((int)before + 1), "موجودی", "  stocktake-trimmed-key  ");
            var replay = service.RecordStocktake(1, checked((int)before + 1), "موجودی", "stocktake-trimmed-key");
            Assert.Equal(first, replay);
            Assert.Equal(before + 1, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='stocktake-trimmed-key'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_replay_normalizes_note_whitespace()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var first = service.RecordStocktake(1, checked((int)before + 1), "  یادداشت شمارش  ", "stocktake-trimmed-note");
            var replay = service.RecordStocktake(1, checked((int)before + 1), "یادداشت شمارش", "stocktake-trimmed-note");
            Assert.Equal(first, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='stocktake-trimmed-note' AND note='یادداشت شمارش'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_replay_treats_blank_and_null_notes_as_same_payload()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var first = service.RecordStocktake(1, checked((int)before + 1), "   ", "stocktake-empty-note");
            var replay = service.RecordStocktake(1, checked((int)before + 1), null, "stocktake-empty-note");
            Assert.Equal(first, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='stocktake-empty-note' AND note IS NULL"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_with_unchanged_count_records_session_and_audit_without_zero_movement()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var sessionId = service.RecordStocktake(1, checked((int)before), "بدون اختلاف", "stocktake-zero-delta");
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE id={sessionId}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_lines WHERE session_id={sessionId} AND difference=0"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed' AND entity_id='1'"));
        });
    }

    [Fact]
    public void Stocktake_identical_replay_succeeds_after_variant_is_deactivated()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            const string operationKey = "stocktake-replay-inactive-variant";
            var first = service.RecordStocktake(1, checked((int)before + 1), "شمارش پیش از غیرفعال‌سازی", operationKey);
            var afterFirst = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            var replay = service.RecordStocktake(1, checked((int)before + 1), "شمارش پیش از غیرفعال‌سازی", operationKey);
            Assert.Equal(first, replay);
            Assert.Equal(afterFirst, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE id={first}"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed' AND entity_id='1'"));
        });
    }


    [Fact]
    public void Stocktake_rejects_negative_count_without_writing_any_records()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, -1, "شمارش منفی", "stocktake-negative-count"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }

    [Fact]
    public void Stocktake_rejects_operation_key_longer_than_128_characters_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var operationKey = new string('k', 129);

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, checked((int)before + 1), "کلید بیش از حد", operationKey));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
        });
    }

    [Fact]
    public void Stocktake_rejects_non_positive_variant_id_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(0, checked((int)before + 1), "شناسه نامعتبر", "stocktake-invalid-variant-id"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }

    [Fact]
    public void Stocktake_rejects_missing_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(999999, checked((int)before + 1), "تنوع ناموجود", "stocktake-missing-variant"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }

    [Fact]
    public void Stocktake_rejects_inactive_variant_on_first_attempt_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.RecordStocktake(1, checked((int)before + 1), "تنوع غیرفعال", "stocktake-inactive-first-attempt"));

            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='stocktake'"));
        });
    }


    [Fact]
    public void Purchase_receipt_rejects_null_line_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var beforeStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() => service.ReceivePurchase(
                null, null, new PurchaseLineInput[] { null! }, null, "purchase-null-line"));
            Assert.Equal(beforeStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-null-line'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_empty_lines_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, Array.Empty<PurchaseLineInput>(), null, "purchase-empty-lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_duplicate_variant_lines_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null,
                    [new PurchaseLineInput(1, 1, 1000), new PurchaseLineInput(1, 2, 1200)],
                    null, "purchase-duplicate-variant"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_zero_quantity_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(1, 0, 1000)],
                    null, "purchase-zero-quantity"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_negative_unit_cost_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            // The fixture leaves purchase_price_toman NULL; seed a known value so
            // the no-write assertion verifies preservation rather than DBNull conversion.
            Execute(database, "UPDATE variants SET purchase_price_toman=321 WHERE id=1");
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var priceBefore = Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(1, 1, -1)],
                    null, "purchase-negative-unit-cost"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(priceBefore, Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
        });
    }

    [Fact]
    public void Purchase_receipt_rolls_back_all_records_when_stock_would_overflow_int32()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Execute(database, "UPDATE variants SET stock_quantity=2147483647,purchase_price_toman=321 WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-OVERFLOW-001",
                    [new PurchaseLineInput(1, 1, 1500)], "نباید ثبت شود", "purchase-stock-overflow"));
            Assert.Equal(2147483647L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(321L, Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-stock-overflow'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_blank_operation_key_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(1, 1, 1000)], null, "   "));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_overlong_operation_key_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var operationKey = new string('k', 129);
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(1, 1, 1000)], null, operationKey));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_nonpositive_variant_id_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(0, 1, 1000)], null, "purchase-zero-variant"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_missing_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(999999, 1, 1000)], null, "purchase-missing-variant"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_inactive_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, null, [new PurchaseLineInput(1, 1, 1000)], null, "purchase-inactive-variant"));
            Assert.Equal(before, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }


    [Fact]
    public void Purchase_receipt_rejects_missing_supplier_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(999999, "INV-MISSING-SUPPLIER", [new PurchaseLineInput(1, 1, 1000)], null, "purchase-missing-supplier"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_inactive_supplier_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده غیرفعال رسید", null, null);
            Execute(database, $"UPDATE suppliers SET is_active=0 WHERE id={supplierId}");
            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(supplierId, "INV-INACTIVE-SUPPLIER", [new PurchaseLineInput(1, 1, 1000)], null, "purchase-inactive-supplier"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_supplier_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var firstSupplier = service.AddSupplier("تأمین‌کننده اصلی کلید", null, null);
            var secondSupplier = service.AddSupplier("تأمین‌کننده جایگزین کلید", null, null);
            const string key = "purchase-replay-changed-supplier";
            var lines = new[] { new PurchaseLineInput(1, 2, 700) };
            var receipt = service.ReceivePurchase(firstSupplier, "INV-SUPPLIER-REPLAY", lines, "یادداشت", key);
            var stock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var firstBalance = service.SupplierBalance(firstSupplier);
            var secondBalance = service.SupplierBalance(secondSupplier);

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(secondSupplier, "INV-SUPPLIER-REPLAY", lines, "یادداشت", key));

            Assert.Equal(stock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(firstBalance, service.SupplierBalance(firstSupplier));
            Assert.Equal(secondBalance, service.SupplierBalance(secondSupplier));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE id={receipt}"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_invoice_number_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "purchase-replay-changed-invoice";
            service.ReceivePurchase(null, "INV-ORIGINAL", [new PurchaseLineInput(1, 2, 700)], null, key);
            var stock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-CHANGED", [new PurchaseLineInput(1, 2, 700)], null, key));

            Assert.Equal(stock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-replay-changed-invoice'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_unit_cost_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "purchase-replay-changed-cost";
            service.ReceivePurchase(null, "INV-COST-REPLAY", [new PurchaseLineInput(1, 2, 700)], null, key);
            var stock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var price = Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-COST-REPLAY", [new PurchaseLineInput(1, 2, 701)], null, key));

            Assert.Equal(stock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(price, Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-replay-changed-cost'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_note_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "purchase-replay-changed-note";
            service.ReceivePurchase(null, "INV-NOTE-REPLAY", [new PurchaseLineInput(1, 2, 700)], "یادداشت اصلی", key);
            var stock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-NOTE-REPLAY", [new PurchaseLineInput(1, 2, 700)], "یادداشت تغییر یافته", key));

            Assert.Equal(stock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-replay-changed-note'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_variant_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var otherVariant = service.AddProduct("تنوع دوم آزمون رسید", null, "PURCHASE-REPLAY-OTHER-001", null, null, 2000, 900, 0, 0);
            const string key = "purchase-replay-changed-variant";
            service.ReceivePurchase(null, "INV-VARIANT-REPLAY", [new PurchaseLineInput(1, 2, 700)], null, key);
            var firstStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var secondStock = Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}");

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-VARIANT-REPLAY", [new PurchaseLineInput(otherVariant, 2, 700)], null, key));

            Assert.Equal(firstStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(secondStock, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-replay-changed-variant'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_rejects_changed_line_set_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var otherVariant = service.AddProduct("تنوع دوم مجموعه اقلام", null, "PURCHASE-REPLAY-SET-001", null, null, 2000, 900, 0, 0);
            const string key = "purchase-replay-changed-line-set";
            service.ReceivePurchase(null, "INV-LINE-SET", [
                new PurchaseLineInput(1, 2, 700),
                new PurchaseLineInput(otherVariant, 3, 800)
            ], null, key);
            var firstStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var secondStock = Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}");

            Assert.Throws<InvalidOperationException>(() =>
                service.ReceivePurchase(null, "INV-LINE-SET", [new PurchaseLineInput(1, 2, 700)], null, key));

            Assert.Equal(firstStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(secondStock, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-replay-changed-line-set'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_normalizes_operation_key_whitespace()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var lines = new[] { new PurchaseLineInput(1, 2, 700) };
            var first = service.ReceivePurchase(null, "INV-KEY-TRIM", lines, null, "  purchase-key-trim-replay  ");
            var replay = service.ReceivePurchase(null, "INV-KEY-TRIM", lines, null, "purchase-key-trim-replay");

            Assert.Equal(first, replay);
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-key-trim-replay'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Purchase_receipt_normalizes_invoice_and_note_whitespace()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "purchase-normalize-invoice-note";
            var receipt = service.ReceivePurchase(null, "  INV-TRIM  ",
                [new PurchaseLineInput(1, 1, 500)], "  توضیح رسید  ", key);
            var replay = service.ReceivePurchase(null, "INV-TRIM",
                [new PurchaseLineInput(1, 1, 500)], "توضیح رسید", key);

            Assert.Equal(receipt, replay);
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE id={receipt} AND invoice_number='INV-TRIM' AND note='توضیح رسید'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
        });
    }

    [Fact]
    public void Purchase_receipt_records_multiple_lines_and_aggregates_supplier_balance()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چندقلمی", null, null);
            var otherVariant = service.AddProduct("کالای چندقلمی دوم", null, "PURCHASE-MULTILINE-002", null, null, 3000, 1200, 0, 0);
            var firstBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var secondBefore = Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}");

            var receipt = service.ReceivePurchase(supplierId, "INV-MULTI-LINE", [
                new PurchaseLineInput(1, 2, 100),
                new PurchaseLineInput(otherVariant, 3, 200)
            ], "رسید چندقلمی", "purchase-multiline-success");

            Assert.Equal(firstBefore + 2, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(secondBefore + 3, Scalar(database, $"SELECT stock_quantity FROM variants WHERE id={otherVariant}"));
            Assert.Equal(800L, Scalar(database, $"SELECT total_toman FROM purchase_receipts WHERE id={receipt}"));
            Assert.Equal(2L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id={receipt}"));
            Assert.Equal(2L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase' AND reference_id={receipt}"));
            Assert.Equal(800L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE receipt_id={receipt} AND entry_type='purchase' AND amount_toman=800"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='{receipt}'"));
        });
    }

    [Fact]
    public void Purchase_receipt_with_zero_total_does_not_create_supplier_debt()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده خرید رایگان", null, null);
            var before = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            var receipt = service.ReceivePurchase(supplierId, "INV-ZERO-TOTAL",
                [new PurchaseLineInput(1, 2, 0)], "نمونه رایگان", "purchase-zero-total");

            Assert.Equal(before + 2, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, $"SELECT total_toman FROM purchase_receipts WHERE id={receipt}"));
            Assert.Equal(0L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE receipt_id={receipt} AND entry_type='purchase'"));
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id={receipt}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase' AND reference_id={receipt}"));
        });
    }


    [Fact]
    public void Supplier_payment_rejects_zero_amount_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده مبلغ صفر", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-ZERO", [new PurchaseLineInput(1, 1, 1000)], null, "pay-zero-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 0, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_payment_rejects_negative_amount_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده مبلغ منفی", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-NEG", [new PurchaseLineInput(1, 1, 1000)], null, "pay-negative-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, -1, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_payment_rejects_unknown_method_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده روش نامعتبر", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-METHOD", [new PurchaseLineInput(1, 1, 1000)], null, "pay-method-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 100, "رمزارز", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_check_payment_requires_reference_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چک بدون شماره", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-CHECK-REF", [new PurchaseLineInput(1, 1, 1000)], null, "pay-check-ref-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 100, "چک", null, "1405/12/29", null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_check_payment_requires_due_date_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چک بدون سررسید", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-CHECK-DATE", [new PurchaseLineInput(1, 1, 1000)], null, "pay-check-date-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 100, "چک", "CHK-100", null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_non_check_payment_rejects_check_due_date_or_image_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت بدون چک", null, null);
            service.ReceivePurchase(supplierId, "INV-NON-CHECK-METADATA",
                [new PurchaseLineInput(1, 1, 1000)], null, "non-check-metadata-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(
                supplierId, 100, "نقدی", null, "1405/12/29", null, null));
            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(
                supplierId, 100, "کارت‌به‌کارت", "TRX-100", null, "/checks/unused.jpg", null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Supplier_payment_rejects_amount_above_outstanding_balance_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده اضافه پرداخت", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-OVER", [new PurchaseLineInput(1, 1, 1000)], null, "pay-over-setup");

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 1001, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_payment_rejects_payment_for_unknown_supplier_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(999999, 100, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_payment_of_exact_outstanding_balance_clears_supplier_balance()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده تسویه کامل", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-EXACT", [new PurchaseLineInput(1, 2, 600)], null, "pay-exact-setup");

            var paymentId = service.RecordSupplierPayment(supplierId, 1200, "نقدی", null, null, null, null);

            Assert.True(paymentId > 0);
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE id={paymentId} AND amount_toman=1200"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE payment_id={paymentId} AND entry_type='payment' AND amount_toman=1200"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_multiple_partial_payments_cannot_exceed_remaining_balance()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چند پرداخت", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-PARTIAL", [new PurchaseLineInput(1, 2, 500)], null, "pay-partial-setup");

            service.RecordSupplierPayment(supplierId, 400, "نقدی", null, null, null, null);
            service.RecordSupplierPayment(supplierId, 300, "کارت‌به‌کارت", null, null, null, null);
            Assert.Equal(300L, service.SupplierBalance(supplierId));

            Assert.Throws<InvalidOperationException>(() => service.RecordSupplierPayment(supplierId, 301, "نقدی", null, null, null, null));

            Assert.Equal(300L, service.SupplierBalance(supplierId));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_check_payment_persists_check_details_and_issued_status()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چک معتبر", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-CHECK-OK", [new PurchaseLineInput(1, 1, 900)], null, "pay-check-ok-setup");

            var paymentId = service.RecordSupplierPayment(supplierId, 500, "چک", "CHK-STAGE61-001", "1405/12/29", "/checks/stage61-001.jpg", "چک بابت بخشی از بدهی");

            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE id={paymentId} AND supplier_id={supplierId} AND amount_toman=500 AND method='چک' AND reference='CHK-STAGE61-001' AND check_due_date='1405/12/29' AND check_image_path='/checks/stage61-001.jpg' AND status='صادر_شده'"));
            Assert.Equal(400L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE payment_id={paymentId} AND entry_type='payment' AND amount_toman=500"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Supplier_card_transfer_payment_is_recorded_as_completed()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده کارت", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-CARD", [new PurchaseLineInput(1, 1, 800)], null, "pay-card-setup");

            var paymentId = service.RecordSupplierPayment(supplierId, 300, "کارت‌به‌کارت", "TRX-STAGE61-001", null, null, "رسید کارت");

            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE id={paymentId} AND method='کارت‌به‌کارت' AND reference='TRX-STAGE61-001' AND status='ثبت_شده'"));
            Assert.Equal(500L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_ledger WHERE payment_id={paymentId} AND entry_type='payment'"));
        });
    }

    [Fact]
    public void Supplier_payment_insert_failure_rolls_back_ledger_and_audit()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده خطای ثبت پرداخت", null, null);
            service.ReceivePurchase(supplierId, "INV-PAY-INSERT-FAIL", [new PurchaseLineInput(1, 1, 1000)], null, "pay-insert-fail-setup");
            Execute(database, "CREATE TRIGGER reject_supplier_payment_insert BEFORE INSERT ON supplier_payments BEGIN SELECT RAISE(ABORT,'payment insert failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordSupplierPayment(supplierId, 500, "نقدی", null, null, null, null));

            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
            Assert.Equal(1000L, service.SupplierBalance(supplierId));
        });
    }


    [Fact]
    public void AdjustStock_replay_with_same_key_does_not_duplicate_stock_movement()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "stock-adjust-replay-stage61";
            service.AdjustStock(1, 2, "اصلاح شمارش", key);
            service.AdjustStock(1, 2, "اصلاح شمارش", key);
            Assert.Equal(8L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE operation_key='stock-adjust-replay-stage61'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_reused_key_with_changed_payload_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "stock-adjust-changed-stage61";
            service.AdjustStock(1, 2, "اصلاح شمارش", key);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, 3, "اصلاح شمارش", key));
            Assert.Equal(8L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE operation_key='stock-adjust-changed-stage61'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_int32_overflow_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET stock_quantity=2147483647 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, 1, "افزایش بیش از حد"));
            Assert.Equal(2147483647L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_reduction_below_zero_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, -100, "کاهش بیش از موجودی"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_zero_delta_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, 0, "بدون تغییر"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_blank_reason_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, 1, "  "));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
        });
    }

    [Fact]
    public void AdjustStock_rejects_unknown_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(999999, 1, "تنظیم نامعتبر"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_defective_stock_int32_overflow_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET defective_quantity=2147483647 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 1, "انتقال با سرریز"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(2147483647L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='defective_out'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_moved_to_defective'"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_insufficient_healthy_stock_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 1, "موجودی ناکافی"));
            Assert.Equal(0L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_moved_to_defective'"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_unknown_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(999999, 1, "تنوع ناموجود"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='defective_out'"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_nonpositive_quantity_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 0, "تعداد صفر"));
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, -1, "تعداد منفی"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
        });
    }

    [Fact]
    public void Defective_operations_reject_invalid_ids_and_oversized_reasons_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET defective_quantity=1 WHERE id=1");
            var service = new InventoryService(database, manager);
            var beforeStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var longReason = new string('x', 501);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(0, 1, "valid reason"));
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 1, longReason));
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(0, 1, "valid reason"));
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(1, 1, longReason));
            Assert.Equal(beforeStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='defective_out'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action IN ('stock_moved_to_defective','defective_disposed')"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_blank_reason_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 1, "  "));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
        });
    }

    [Fact]
    public void DisposeDefective_rejects_quantity_above_defective_stock_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET defective_quantity=1 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(1, 2, "خروج بیش از موجودی معیوب"));
            Assert.Equal(1L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='defective_disposed'"));
        });
    }

    [Fact]
    public void DisposeDefective_rejects_unknown_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(999999, 1, "تنوع ناموجود"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='defective_disposed'"));
        });
    }

    [Fact]
    public void DisposeDefective_rejects_nonpositive_quantity_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(1, 0, "تعداد صفر"));
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(1, -1, "تعداد منفی"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
        });
    }

    [Fact]
    public void DisposeDefective_rejects_blank_reason_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET defective_quantity=1 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.DisposeDefective(1, 1, "  "));
            Assert.Equal(1L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
        });
    }


    [Fact]
    public void AdjustStock_rejects_inactive_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AdjustStock(1, 1, "تغییر تنوع غیرفعال"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void MoveToDefective_rejects_inactive_variant_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.MoveToDefective(1, 1, "انتقال تنوع غیرفعال"));
            Assert.Equal(6L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM defective_movements"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='defective_out'"));
        });
    }

    [Fact]
    public void Inventory_search_excludes_inactive_products_and_variants()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            Execute(database, "UPDATE products SET is_active=0 WHERE id=(SELECT product_id FROM variants WHERE id=2)");
            var rows = new InventoryService(database, manager).Search();
            Assert.DoesNotContain(rows, row => row.VariantId == 1 || row.VariantId == 2);
            Assert.Contains(rows, row => row.VariantId == 3);
        });
    }

    [Fact]
    public void Inventory_search_trims_query_whitespace_before_matching()
    {
        WithDatabase((database, _, manager) =>
        {
            var rows = new InventoryService(database, manager).Search("  TIYA-DEMO-001  ");
            var row = Assert.Single(rows);
            Assert.Equal(1L, row.VariantId);
        });
    }

    [Fact]
    public void Supplier_list_excludes_inactive_suppliers()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(name,is_active) VALUES('تأمین‌کننده فعال',1),('تأمین‌کننده غیرفعال',0)");
            var rows = new InventoryService(database, manager).Suppliers();
            Assert.Contains(rows, row => row.Name == "تأمین‌کننده فعال");
            Assert.DoesNotContain(rows, row => row.Name == "تأمین‌کننده غیرفعال");
        });
    }

    [Fact]
    public void AddProduct_rejects_oversized_text_fields_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var beforeProducts = Scalar(database, "SELECT COUNT(*) FROM products");
            var beforeVariants = Scalar(database, "SELECT COUNT(*) FROM variants");
            Assert.Throws<InvalidOperationException>(() => service.AddProduct(new string('x', 201), null, "MAX-NAME", null, null, 100, 50, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("Valid", new string('x', 101), "MAX-CATEGORY", null, null, 100, 50, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("Valid", null, new string('x', 101), null, null, 100, 50, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("Valid", null, "MAX-SIZE", new string('x', 51), null, 100, 50, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("Valid", null, "MAX-COLOR", null, new string('x', 51), 100, 50, 0, 0));
            Assert.Equal(beforeProducts, Scalar(database, "SELECT COUNT(*) FROM products"));
            Assert.Equal(beforeVariants, Scalar(database, "SELECT COUNT(*) FROM variants"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='opening'"));
        });
    }

    [Fact]
    public void AddProduct_rejects_blank_name_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("  ", null, "NEW-BLANK-NAME", null, null, 100, 50, 0, 0));
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM products"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'"));
        });
    }

    [Fact]
    public void AddProduct_rejects_blank_barcode_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("کالای بدون بارکد", null, "  ", null, null, 100, 50, 0, 0));
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM products"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'"));
        });
    }

    [Fact]
    public void AddProduct_rejects_negative_prices_and_stock_inputs_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("قیمت فروش منفی", null, "NEW-NEG-SALE", null, null, -1, 50, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("قیمت خرید منفی", null, "NEW-NEG-PURCHASE", null, null, 100, -1, 0, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("موجودی افتتاحیه منفی", null, "NEW-NEG-STOCK", null, null, 100, 50, -1, 0));
            Assert.Throws<InvalidOperationException>(() => service.AddProduct("حداقل موجودی منفی", null, "NEW-NEG-MIN", null, null, 100, 50, 0, -1));
            Assert.Equal(5L, Scalar(database, "SELECT COUNT(*) FROM products"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM variants WHERE barcode LIKE 'NEW-%'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'"));
        });
    }

    [Fact]
    public void AddProduct_duplicate_barcode_rolls_back_product_and_audit()
    {
        WithDatabase((database, _, manager) =>
        {
            // Initialize seeds demo inventory, so use a test-only barcode and capture
            // the existing row counts before creating the conflicting variant.
            var baselineProducts = Scalar(database, "SELECT COUNT(*) FROM products");
            var baselineVariants = Scalar(database, "SELECT COUNT(*) FROM variants");
            var baselineOpeningMovements = Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='opening'");
            var baselineProductAudit = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'");
            Execute(database, "INSERT INTO products(id,name) VALUES(100,'کالای موجود')");
            Execute(database, "INSERT INTO variants(id,product_id,barcode,sale_price_toman,purchase_price_toman,stock_quantity,min_stock_quantity) VALUES(200,100,'TIYA-STAGE61-DUP-001',100,50,2,0)");
            Execute(database, "INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note) VALUES(200,'opening',2,'variant',200,'موجودی افتتاحیه')");

            var service = new InventoryService(database, manager);
            Assert.Throws<SqliteException>(() => service.AddProduct("بارکد تکراری", null, "TIYA-STAGE61-DUP-001", null, null, 100, 50, 2, 0));
            Assert.Equal(baselineProducts + 1, Scalar(database, "SELECT COUNT(*) FROM products"));
            Assert.Equal(baselineVariants + 1, Scalar(database, "SELECT COUNT(*) FROM variants"));
            Assert.Equal(baselineProductAudit, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='product.created'"));
            Assert.Equal(baselineOpeningMovements + 1, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='opening'"));
            Assert.Equal(2L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=200"));
        });
    }


    [Fact]
    public void AddSupplier_trims_name_mobile_and_note_before_persisting()
    {
        WithDatabase((database, _, manager) =>
        {
            var id = new InventoryService(database, manager).AddSupplier("  تأمین‌کننده آزمون  ", " 09120000000 ", "  یادداشت آزمون  ");
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name,mobile,note FROM suppliers WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("تأمین‌کننده آزمون", reader.GetString(0));
            Assert.Equal("09120000000", reader.GetString(1));
            Assert.Equal("یادداشت آزمون", reader.GetString(2));
        });
    }

    [Fact]
    public void AddSupplier_rejects_oversized_text_fields_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var beforeSuppliers = Scalar(database, "SELECT COUNT(*) FROM suppliers");
            Assert.Throws<InvalidOperationException>(() => service.AddSupplier(new string('x', 201), null, null));
            Assert.Throws<InvalidOperationException>(() => service.AddSupplier("Valid supplier", new string('1', 51), null));
            Assert.Throws<InvalidOperationException>(() => service.AddSupplier("Valid supplier", null, new string('x', 501)));
            Assert.Equal(beforeSuppliers, Scalar(database, "SELECT COUNT(*) FROM suppliers"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier.created'"));
        });
    }

    [Fact]
    public void AddSupplier_rejects_whitespace_name_without_writes()
    {
        WithDatabase((database, _, manager) =>
        {
            var beforeSuppliers = Scalar(database, "SELECT COUNT(*) FROM suppliers");
            var beforeAudit = Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier.created'");
            Assert.Throws<InvalidOperationException>(() =>
                new InventoryService(database, manager).AddSupplier("   ", "09120000000", "یادداشت"));
            Assert.Equal(beforeSuppliers, Scalar(database, "SELECT COUNT(*) FROM suppliers"));
            Assert.Equal(beforeAudit, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier.created'"));
        });
    }

    [Fact]
    public void AddSupplier_preserves_null_optional_mobile_and_note()
    {
        WithDatabase((database, _, manager) =>
        {
            var id = new InventoryService(database, manager).AddSupplier("تأمین‌کننده بدون اطلاعات تماس", null, null);
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT mobile,note FROM suppliers WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
        });
    }

    [Fact]
    public void Supplier_list_is_alphabetical_and_returns_saved_mobile_numbers()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            service.AddSupplier("تأمین‌کننده ز", "09120000009", null);
            service.AddSupplier("تأمین‌کننده الف", "09120000001", null);
            var suppliers = service.Suppliers();
            var first = Array.FindIndex(suppliers.ToArray(), x => x.Name == "تأمین‌کننده الف");
            var second = Array.FindIndex(suppliers.ToArray(), x => x.Name == "تأمین‌کننده ز");
            Assert.True(first >= 0);
            Assert.True(second > first);
            Assert.Equal("09120000001", suppliers[first].Mobile);
            Assert.Equal("09120000009", suppliers[second].Mobile);
        });
    }

    [Fact]
    public void AddProduct_trims_all_product_and_variant_text_fields()
    {
        WithDatabase((database, _, manager) =>
        {
            var variantId = new InventoryService(database, manager).AddProduct(
                "  محصول آزمایشی  ", "  پوشاک  ", "  TIYA-TRIM-001  ", "  ۴۰  ", "  آبی  ", 120000, 70000, 0, 2);
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT p.name,p.category,v.barcode,v.size,v.color
                FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id
                """;
            cmd.Parameters.AddWithValue("$id", variantId);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("محصول آزمایشی", reader.GetString(0));
            Assert.Equal("پوشاک", reader.GetString(1));
            Assert.Equal("TIYA-TRIM-001", reader.GetString(2));
            Assert.Equal("۴۰", reader.GetString(3));
            Assert.Equal("آبی", reader.GetString(4));
        });
    }

    [Fact]
    public void AddProduct_allows_null_purchase_price_and_zero_opening_stock_without_movement()
    {
        WithDatabase((database, _, manager) =>
        {
            var beforeMovements = Scalar(database, "SELECT COUNT(*) FROM stock_movements");
            var variantId = new InventoryService(database, manager).AddProduct(
                "کالای بدون قیمت خرید", null, "TIYA-NO-COST-001", null, null, 0, null, 0, 0);
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT purchase_price_toman,stock_quantity FROM variants WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", variantId);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(0));
            Assert.Equal(0, reader.GetInt32(1));
            Assert.Equal(beforeMovements, Scalar(database, "SELECT COUNT(*) FROM stock_movements"));
        });
    }

    [Fact]
    public void AddProduct_accepts_zero_prices_and_zero_minimum_stock()
    {
        WithDatabase((database, _, manager) =>
        {
            var variantId = new InventoryService(database, manager).AddProduct(
                "کالای رایگان", null, "TIYA-ZERO-PRICE-001", null, null, 0, 0, 0, 0);
            Assert.Equal(0, Scalar(database, $"SELECT sale_price_toman FROM variants WHERE id={variantId}"));
            Assert.Equal(0, Scalar(database, $"SELECT purchase_price_toman FROM variants WHERE id={variantId}"));
            Assert.Equal(0, Scalar(database, $"SELECT min_stock_quantity FROM variants WHERE id={variantId}"));
        });
    }

    [Fact]
    public void Inventory_search_matches_product_name()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("جستجوی نام منحصربه‌فرد", null, "TIYA-SEARCH-NAME-001", null, null, 100, 50, 1, 0);
            Assert.Contains(service.Search("نام منحصربه‌فرد"), x => x.VariantId == id);
        });
    }

    [Fact]
    public void Inventory_search_matches_barcode()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("کالای بارکد", null, "TIYA-SEARCH-BARCODE-002", null, null, 100, 50, 1, 0);
            Assert.Contains(service.Search("SEARCH-BARCODE-002"), x => x.VariantId == id);
        });
    }

    [Fact]
    public void Inventory_search_matches_size()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("کالای سایز", null, "TIYA-SEARCH-SIZE-003", "سایز-خاص-۳۹", null, 100, 50, 1, 0);
            Assert.Contains(service.Search("سایز-خاص-۳۹"), x => x.VariantId == id);
        });
    }

    [Fact]
    public void Inventory_search_matches_color()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("کالای رنگ", null, "TIYA-SEARCH-COLOR-004", null, "رنگ-خاص-بنفش", 100, 50, 1, 0);
            Assert.Contains(service.Search("رنگ-خاص-بنفش"), x => x.VariantId == id);
        });
    }

    [Fact]
    public void Inventory_search_returns_current_stock_price_and_defective_fields()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var id = service.AddProduct("کالای وضعیت موجودی", null, "TIYA-SEARCH-STOCK-005", "۴۲", "سبز", 250000, 125000, 3, 2);
            service.MoveToDefective(id, 1, "آزمون فیلدهای موجودی");
            var row = Assert.Single(service.Search("TIYA-SEARCH-STOCK-005"));
            Assert.Equal("کالای وضعیت موجودی", row.ProductName);
            Assert.Equal(250000, row.SalePrice);
            Assert.Equal(125000, row.PurchasePrice);
            Assert.Equal(2, row.Stock);
            Assert.Equal(2, row.MinimumStock);
            Assert.Equal(1, row.DefectiveStock);
            Assert.True(row.IsLowStock);
        });
    }

    [Fact]
    public void Inventory_search_without_query_returns_all_active_seeded_and_new_variants()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var before = service.Search().Count;
            var id = service.AddProduct("کالای جستجوی بدون فیلتر", null, "TIYA-SEARCH-ALL-006", null, null, 100, 50, 0, 0);
            var rows = service.Search();
            Assert.Equal(before + 1, rows.Count);
            Assert.Contains(rows, x => x.VariantId == id);
        });
    }


    [Fact]
    public void Purchase_receipt_rejects_line_total_overflow_before_writing_any_records()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var beforeStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var exception = Assert.Throws<InvalidOperationException>(() => service.ReceivePurchase(
                null, "OVERFLOW-LINE", [new PurchaseLineInput(1, 2, long.MaxValue)],
                "overflow", "stage61-purchase-line-overflow"));
            Assert.Contains("رسید خرید", exception.Message);
            Assert.IsType<OverflowException>(exception.InnerException);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='stage61-purchase-line-overflow'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(beforeStock, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase'"));
        });
    }

    [Fact]
    public void Purchase_receipt_rejects_aggregate_total_overflow_before_writing_any_records()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var beforeOne = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var beforeTwo = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2");
            var exception = Assert.Throws<InvalidOperationException>(() => service.ReceivePurchase(
                null, "OVERFLOW-TOTAL",
                [new PurchaseLineInput(1, 1, long.MaxValue), new PurchaseLineInput(2, 1, 1)],
                "overflow", "stage61-purchase-total-overflow"));
            Assert.Contains("رسید خرید", exception.Message);
            Assert.IsType<OverflowException>(exception.InnerException);
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='stage61-purchase-total-overflow'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(beforeOne, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(beforeTwo, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase'"));
        });
    }

    [Fact]
    public void Purchase_receipt_without_supplier_updates_stock_without_creating_supplier_ledger()
    {
        WithDatabase((database, _, manager) =>
        {
            var beforeStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var receiptId = new InventoryService(database, manager).ReceivePurchase(
                null, "CASH-PURCHASE-001", [new PurchaseLineInput(1, 3, 12500)],
                "خرید نقدی بدون تأمین‌کننده", "stage61-purchase-no-supplier");
            Assert.Equal(beforeStock + 3, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(12500L, Scalar(database, "SELECT purchase_price_toman FROM variants WHERE id=1"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE receipt_id=" + receiptId));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=" + receiptId));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase' AND reference_id=" + receiptId));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='" + receiptId + "'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_succeeds_after_supplier_deactivation_without_duplicate_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(id,name,is_active) VALUES(20,'تأمین‌کننده خرید تکراری',1)");
            var service = new InventoryService(database, manager);
            var lines = new[] { new PurchaseLineInput(1, 2, 9000) };
            const string key = "stage61-purchase-replay-inactive-supplier";
            var first = service.ReceivePurchase(20, "INV-REPLAY-INACTIVE", lines, "یادداشت", key);
            var stockAfterFirst = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE suppliers SET is_active=0 WHERE id=20");
            var replay = service.ReceivePurchase(20, "INV-REPLAY-INACTIVE", lines, "یادداشت", key);
            Assert.Equal(first, replay);
            Assert.Equal(stockAfterFirst, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='" + key + "'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase' AND reference_id=" + first));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='" + first + "'"));
        });
    }

    [Fact]
    public void Supplier_balance_reconciles_purchase_and_payment_entries_per_supplier()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(id,name,is_active) VALUES(20,'تأمین‌کننده الف',1),(21,'تأمین‌کننده ب',1)");
            Execute(database, "INSERT INTO supplier_ledger(supplier_id,entry_type,amount_toman,note,created_by) VALUES(20,'purchase',100000,'خرید اول','qa-manager'),(20,'purchase',25000,'خرید دوم','qa-manager'),(20,'payment',40000,'پرداخت','qa-manager'),(21,'purchase',900000,'خرید دیگر','qa-manager')");
            var service = new InventoryService(database, manager);
            Assert.Equal(85000L, service.SupplierBalance(20));
            Assert.Equal(900000L, service.SupplierBalance(21));
        });
    }

    [Fact]
    public void Supplier_balance_returns_zero_for_supplier_without_ledger_entries()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(id,name,is_active) VALUES(20,'تأمین‌کننده بدون گردش',1)");
            Assert.Equal(0L, new InventoryService(database, manager).SupplierBalance(20));
        });
    }

    [Fact]
    public void Supplier_cash_payment_persists_registered_status_and_null_check_fields()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(id,name,is_active) VALUES(20,'تأمین‌کننده نقدی',1)");
            Execute(database, "INSERT INTO supplier_ledger(supplier_id,entry_type,amount_toman,note,created_by) VALUES(20,'purchase',50000,'خرید','qa-manager')");
            var paymentId = new InventoryService(database, manager).RecordSupplierPayment(
                20, 12000, "نقدی", null, null, null, "پرداخت نقدی");
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT status,reference,check_due_date,check_image_path,note FROM supplier_payments WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", paymentId);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("ثبت_شده", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.IsDBNull(2));
            Assert.True(reader.IsDBNull(3));
            Assert.Equal("پرداخت نقدی", reader.GetString(4));
            Assert.Equal(38000L, new InventoryService(database, manager).SupplierBalance(20));
        });
    }

    [Fact]
    public void Supplier_check_payment_persists_image_path_and_note()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "INSERT INTO suppliers(id,name,is_active) VALUES(20,'تأمین‌کننده چک',1)");
            Execute(database, "INSERT INTO supplier_ledger(supplier_id,entry_type,amount_toman,note,created_by) VALUES(20,'purchase',80000,'خرید','qa-manager')");
            var paymentId = new InventoryService(database, manager).RecordSupplierPayment(
                20, 30000, "چک", "CHK-STAGE61-001", "2027-01-15", "C:\\tiya\\checks\\stage61-001.jpg", "چک بابت تسویه بخشی");
            using var db = database.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT status,reference,check_due_date,check_image_path,note FROM supplier_payments WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", paymentId);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("صادر_شده", reader.GetString(0));
            Assert.Equal("CHK-STAGE61-001", reader.GetString(1));
            Assert.Equal("2027-01-15", reader.GetString(2));
            Assert.Equal("C:\\tiya\\checks\\stage61-001.jpg", reader.GetString(3));
            Assert.Equal("چک بابت تسویه بخشی", reader.GetString(4));
            Assert.Equal(50000L, new InventoryService(database, manager).SupplierBalance(20));
        });
    }


    [Fact]
    public void Purchase_receipt_replay_accepts_reordered_lines_without_duplicate_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "stage61-purchase-reordered-lines";
            var first = service.ReceivePurchase(null, "ORDER-INDEPENDENT",
                [new PurchaseLineInput(1, 2, 11000), new PurchaseLineInput(2, 3, 15000)],
                "same payload", key);
            var stockOne = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var stockTwo = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2");
            var replay = service.ReceivePurchase(null, "ORDER-INDEPENDENT",
                [new PurchaseLineInput(2, 3, 15000), new PurchaseLineInput(1, 2, 11000)],
                "same payload", key);
            Assert.Equal(first, replay);
            Assert.Equal(stockOne, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(stockTwo, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='" + key + "'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=" + first));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase' AND reference_id=" + first));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='" + first + "'"));
        });
    }

    [Fact]
    public void Purchase_receipt_replay_succeeds_after_variant_deactivation_without_duplicate_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "stage61-purchase-replay-inactive-variant";
            var lines = new[] { new PurchaseLineInput(1, 2, 12500) };
            var first = service.ReceivePurchase(null, "INACTIVE-VARIANT-REPLAY", lines, "same payload", key);
            var stockAfterFirst = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Execute(database, "UPDATE variants SET is_active=0 WHERE id=1");
            var replay = service.ReceivePurchase(null, "INACTIVE-VARIANT-REPLAY", lines, "same payload", key);
            Assert.Equal(first, replay);
            Assert.Equal(stockAfterFirst, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='" + key + "'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=" + first));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase' AND reference_id=" + first));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='" + first + "'"));
        });
    }

    [Fact]
    public void Zero_total_purchase_receipt_replay_is_idempotent_without_supplier_ledger()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            const string key = "stage61-zero-total-purchase-replay";
            var lines = new[] { new PurchaseLineInput(1, 2, 0) };
            var beforeStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var first = service.ReceivePurchase(null, "ZERO-TOTAL-REPLAY", lines, "zero cost", key);
            var stockAfterFirst = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var replay = service.ReceivePurchase(null, "ZERO-TOTAL-REPLAY", lines, "zero cost", key);
            Assert.Equal(first, replay);
            Assert.Equal(beforeStock + 2, stockAfterFirst);
            Assert.Equal(stockAfterFirst, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='" + key + "' AND total_toman=0"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id=" + first + " AND line_total_toman=0"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='purchase' AND reference_id=" + first));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE receipt_id=" + first));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='" + first + "'"));
        });
    }


    [Fact]
    public void Supplier_split_payment_supports_all_check_without_creating_zero_value_cash_payment()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت تمام‌چک", null, null);
            service.ReceivePurchase(supplierId, "INV-SPLIT-PAY-CHECK-ONLY",
                [new PurchaseLineInput(1, 1, 7000)], null, "split-check-only-setup");
            const string key = "supplier-all-check-stage61";

            var first = service.RecordSupplierPaymentSplit(
                supplierId, 7000, 0, "CHK-ALL-7000", "1406/01/15", null, null, key);
            var replay = service.RecordSupplierPaymentSplit(
                supplierId, 7000, 0, "CHK-ALL-7000", "1406/01/15", null, null, key);

            Assert.Equal(first, replay);
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(0L, Scalar(database,
                $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='نقدی'"));
            Assert.Equal(1L, Scalar(database,
                $"SELECT COUNT(*) FROM supplier_payments WHERE supplier_id={supplierId} AND method='چک' AND amount_toman=7000 AND reference='CHK-ALL-7000'"));
            Assert.Equal(1L, Scalar(database,
                $"SELECT COUNT(*) FROM supplier_ledger WHERE supplier_id={supplierId} AND entry_type='payment' AND amount_toman=7000"));
            Assert.Equal(1L, Scalar(database,
                $"SELECT COUNT(*) FROM supplier_payment_batches WHERE operation_key='{key}' AND cash_amount_toman=0 AND check_amount_toman=7000 AND cash_payment_id IS NULL"));
        });
    }


    [Fact]
    public void Supplier_split_payment_rolls_back_both_legs_and_batch_when_audit_insert_fails()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده برگشت ممیزی پرداخت", null, null);
            service.ReceivePurchase(supplierId, "INV-SPLIT-PAY-AUDIT-ROLLBACK",
                [new PurchaseLineInput(1, 1, 10000)], null, "split-pay-audit-setup");
            Execute(database, "CREATE TRIGGER reject_supplier_payment_audit BEFORE INSERT ON audit_log WHEN NEW.action='supplier_payment_recorded' BEGIN SELECT RAISE(ABORT,'audit failure'); END");

            Assert.Throws<SqliteException>(() => service.RecordSupplierPaymentSplit(
                supplierId, 10000, 90, "CHK-AUDIT-ROLLBACK", "1406/01/20", null, null,
                "supplier-split-audit-rollback-stage61"));

            Assert.Equal(10000L, service.SupplierBalance(supplierId));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_payment_batches"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    private static void WithDatabase(Action<PosDatabase, UserSession, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-inventory-auth-{Guid.NewGuid():N}.db");
        try
        {
            // Pass the isolated path directly: TIYA_DB_PATH is process-global and
            // concurrent test classes can otherwise redirect each other's databases.
            var database = new PosDatabase(path);
            database.Initialize();
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-stage61','QA Seller','qa-only','seller',1)");
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-manager','QA Manager','qa-only','manager',1)");
            action(database, LoadSession(database, "qa-stage61"), LoadSession(database, "qa-manager"));
        }
        finally
        {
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

    [Fact]
    public void Concurrent_purchase_receipt_retries_with_same_operation_key_commit_once()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده رسید هم‌زمان", null, null);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            const string key = "stage61-concurrent-purchase-same-key";
            var lines = new[] { new PurchaseLineInput(1, 2, 1200) };
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Purchase receipt start gate timed out."));
                try { return (Id: service.ReceivePurchase(supplierId, "INV-CONCURRENT-SAME", lines, "رسید هم‌زمان", key), Error: (Exception?)null); }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.Equal(outcomes[0].Id, outcomes[1].Id);
            Assert.True(outcomes[0].Id > 0);
            Assert.Equal(stockBefore + 2, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='purchase'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
            Assert.Equal(2400L, service.SupplierBalance(supplierId));
        });
    }

    [Fact]
    public void Concurrent_distinct_purchase_receipts_preserve_shared_stock_and_supplier_ledger_totals()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده چند رسید هم‌زمان", null, null);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            using var gate = new Barrier(2);

            var requests = new[]
            {
                (Key: "stage61-concurrent-purchase-a", Invoice: "INV-CONCURRENT-A", Quantity: 2, Cost: 1200L),
                (Key: "stage61-concurrent-purchase-b", Invoice: "INV-CONCURRENT-B", Quantity: 3, Cost: 1300L)
            };
            var attempts = requests.Select(request => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Distinct purchase start gate timed out."));
                try
                {
                    var id = service.ReceivePurchase(supplierId, request.Invoice,
                        [new PurchaseLineInput(1, request.Quantity, request.Cost)], null, request.Key);
                    return (Id: id, Error: (Exception?)null);
                }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.Equal(2, outcomes.Select(outcome => outcome.Id).Distinct().Count());
            Assert.Equal(stockBefore + 5, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(5L, Scalar(database, "SELECT SUM(quantity_delta) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(6300L, service.SupplierBalance(supplierId));
            Assert.Equal(6300L, Scalar(database, "SELECT SUM(amount_toman) FROM supplier_ledger WHERE entry_type='purchase'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
        });
    }

    [Fact]
    public void Concurrent_supplier_payment_retries_with_same_operation_key_commit_once()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت هم‌زمان", null, null);
            service.ReceivePurchase(supplierId, "INV-CONCURRENT-PAY-SETUP",
                [new PurchaseLineInput(1, 2, 1000)], null, "stage61-concurrent-pay-setup");
            const string key = "stage61-concurrent-supplier-payment";
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Supplier payment start gate timed out."));
                try
                {
                    return (Id: service.RecordSupplierPayment(supplierId, 750, "نقدی", null, null, null,
                        "پرداخت هم‌زمان", key), Error: (Exception?)null);
                }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.Equal(outcomes[0].Id, outcomes[1].Id);
            Assert.True(outcomes[0].Id > 0);
            Assert.Equal(1250L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payments WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Concurrent_distinct_supplier_partial_payments_cannot_overpay_outstanding_balance()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت جزئی هم‌زمان", null, null);
            service.ReceivePurchase(supplierId, "INV-CONCURRENT-PARTIAL",
                [new PurchaseLineInput(1, 2, 500)], null, "stage61-concurrent-partial-setup");
            using var gate = new Barrier(2);

            var attempts = new[] { "stage61-concurrent-partial-a", "stage61-concurrent-partial-b" }
                .Select(key => Task.Run(() =>
                {
                    if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                        return (Succeeded: false, Error: (Exception?)new TimeoutException("Partial payment start gate timed out."));
                    try
                    {
                        service.RecordSupplierPayment(supplierId, 700, "نقدی", null, null, null, null, key);
                        return (Succeeded: true, Error: (Exception?)null);
                    }
                    catch (Exception error) { return (Succeeded: false, Error: error); }
                })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, outcome => outcome.Succeeded);
            Assert.Single(outcomes, outcome => outcome.Error is InvalidOperationException);
            Assert.DoesNotContain(outcomes, outcome => outcome.Error is TimeoutException);
            Assert.Equal(300L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }

    [Fact]
    public void Concurrent_supplier_split_payment_retries_commit_one_cash_check_batch_and_audit()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var supplierId = service.AddSupplier("تأمین‌کننده پرداخت ترکیبی هم‌زمان", null, null);
            service.ReceivePurchase(supplierId, "INV-CONCURRENT-SPLIT",
                [new PurchaseLineInput(1, 1, 10000)], null, "stage61-concurrent-split-setup");
            const string key = "stage61-concurrent-supplier-split";
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Split payment start gate timed out."));
                try
                {
                    return (Id: service.RecordSupplierPaymentSplit(supplierId, 10000, 90, "CHK-CONCURRENT-900",
                        "1405/12/29", null, "پرداخت ترکیبی هم‌زمان", key), Error: (Exception?)null);
                }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.Equal(outcomes[0].Id, outcomes[1].Id);
            Assert.True(outcomes[0].Id > 0);
            Assert.Equal(0L, service.SupplierBalance(supplierId));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM supplier_payment_batches WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments WHERE method='نقدی' AND amount_toman=9000"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM supplier_payments WHERE method='چک' AND amount_toman=1000 AND reference='CHK-CONCURRENT-900'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='payment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='supplier_payment_recorded'"));
        });
    }



    [Fact]
    public void Concurrent_stocktake_retries_with_same_operation_key_commit_once()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var countedQuantity = checked((int)stockBefore + 2);
            const string key = "stage61-concurrent-stocktake-same-key";
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Stocktake retry start gate timed out."));
                try
                {
                    return (Id: service.RecordStocktake(1, countedQuantity, "شمارش هم‌زمان", key), Error: (Exception?)null);
                }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.Equal(outcomes[0].Id, outcomes[1].Id);
            Assert.True(outcomes[0].Id > 0);
            Assert.Equal(countedQuantity, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='stocktake'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed'"));
        });
    }

    [Fact]
    public void Concurrent_stocktake_reusing_operation_key_with_different_counts_allows_only_one_payload()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var counts = new[] { checked((int)stockBefore + 1), checked((int)stockBefore + 3) };
            const string key = "stage61-concurrent-stocktake-conflicting-key";
            using var gate = new Barrier(2);

            var attempts = counts.Select(count => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Count: count, Succeeded: false, Error: (Exception?)new TimeoutException("Conflicting stocktake start gate timed out."));
                try
                {
                    service.RecordStocktake(1, count, "شمارش با کلید مشترک", key);
                    return (Count: count, Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Count: count, Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, outcome => outcome.Succeeded);
            Assert.Single(outcomes, outcome => outcome.Error is InvalidOperationException);
            Assert.DoesNotContain(outcomes, outcome => outcome.Error is TimeoutException);
            var winningCount = Assert.Single(outcomes, outcome => outcome.Succeeded).Count;
            Assert.Equal(winningCount, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stocktake_sessions WHERE operation_key='{key}'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(winningCount - stockBefore, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='stocktake'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed'"));
        });
    }

    [Fact]
    public void Concurrent_distinct_stocktakes_on_same_variant_preserve_final_count_and_movement_reconciliation()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var counts = new[] { checked((int)stockBefore + 2), checked((int)stockBefore + 5) };
            var keys = new[] { "stage61-concurrent-stocktake-a", "stage61-concurrent-stocktake-b" };
            using var gate = new Barrier(2);

            var attempts = counts.Select((count, index) => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Id: 0L, Error: (Exception?)new TimeoutException("Distinct stocktake start gate timed out."));
                try
                {
                    return (Id: service.RecordStocktake(1, count, "دو شمارش هم‌زمان", keys[index]), Error: (Exception?)null);
                }
                catch (Exception error) { return (Id: 0L, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.All(outcomes, outcome => Assert.True(outcome.Id > 0));
            Assert.Equal(2, outcomes.Select(outcome => outcome.Id).Distinct().Count());

            var finalStock = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Contains(finalStock, counts.Select(count => (long)count));
            Assert.Equal(finalStock - stockBefore, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='stocktake'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stocktake_sessions"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stocktake_lines"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='stocktake'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stocktake_completed'"));
        });
    }


    [Fact]
    public void Concurrent_distinct_stock_adjustments_preserve_shared_quantity_movement_and_audit_totals()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var requests = new[]
            {
                (Delta: 2, Key: "stage61-concurrent-adjustment-a"),
                (Delta: 3, Key: "stage61-concurrent-adjustment-b")
            };
            using var gate = new Barrier(2);

            var attempts = requests.Select(request => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Stock adjustment start gate timed out."));
                try
                {
                    service.AdjustStock(1, request.Delta, "اصلاح موجودی هم‌زمان", request.Key);
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded));
            Assert.Equal(stockBefore + 5, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments"));
            Assert.Equal(5L, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_adjustments"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(5L, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void Concurrent_defective_transfers_cannot_move_more_than_available_healthy_stock()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var healthyBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            Assert.Equal(6L, healthyBefore);
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Defective transfer start gate timed out."));
                try
                {
                    service.MoveToDefective(1, 4, "انتقال هم‌زمان به معیوب");
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, outcome => outcome.Succeeded);
            Assert.Single(outcomes, outcome => outcome.Error is InvalidOperationException);
            Assert.DoesNotContain(outcomes, outcome => outcome.Error is TimeoutException);
            Assert.Equal(2L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(4L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM defective_movements WHERE movement_type='to_defective'"));
            Assert.Equal(4L, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) * -1 FROM stock_movements WHERE movement_type='defective_out'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_moved_to_defective'"));
        });
    }

    [Fact]
    public void Concurrent_defective_disposals_cannot_exceed_available_defective_quantity()
    {
        WithDatabase((database, _, manager) =>
        {
            Execute(database, "UPDATE variants SET defective_quantity=5 WHERE id=1");
            var service = new InventoryService(database, manager);
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Defective disposal start gate timed out."));
                try
                {
                    service.DisposeDefective(1, 4, "امحای هم‌زمان کالای معیوب");
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, outcome => outcome.Succeeded);
            Assert.Single(outcomes, outcome => outcome.Error is InvalidOperationException);
            Assert.DoesNotContain(outcomes, outcome => outcome.Error is TimeoutException);
            Assert.Equal(1L, Scalar(database, "SELECT defective_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM defective_movements WHERE movement_type='disposed'"));
            Assert.Equal(4L, Scalar(database, "SELECT SUM(quantity) FROM defective_movements WHERE movement_type='disposed'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='defective_disposed'"));
        });
    }


    [Fact]
    public void Concurrent_adjust_stock_retries_with_same_operation_key_and_payload_commit_once()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            const int delta = 2;
            const string key = "stage61-concurrent-adjust-stock-same-key";
            using var gate = new Barrier(2);

            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Stock adjustment retry start gate timed out."));
                try
                {
                    service.AdjustStock(1, delta, "اصلاح هم‌زمان با کلید یکسان", key);
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded));
            Assert.Equal(stockBefore + delta, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_adjustments WHERE operation_key='{key}'"));
            Assert.Equal(delta, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_adjustments"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(delta, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void Concurrent_adjust_stock_reusing_key_with_different_payloads_allows_only_one_and_rejects_other_without_side_effects()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var deltas = new[] { 1, 3 };
            const string key = "stage61-concurrent-adjust-stock-conflicting-key";
            using var gate = new Barrier(2);

            var attempts = deltas.Select(delta => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Delta: delta, Succeeded: false, Error: (Exception?)new TimeoutException("Conflicting stock adjustment start gate timed out."));
                try
                {
                    service.AdjustStock(1, delta, "اصلاح با کلید مشترک", key);
                    return (Delta: delta, Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Delta: delta, Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.Single(outcomes, outcome => outcome.Succeeded);
            Assert.Single(outcomes, outcome => outcome.Error is InvalidOperationException);
            Assert.DoesNotContain(outcomes, outcome => outcome.Error is TimeoutException);
            var winningDelta = Assert.Single(outcomes, outcome => outcome.Succeeded).Delta;
            Assert.Equal(stockBefore + winningDelta, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM stock_adjustments WHERE operation_key='{key}'"));
            Assert.Equal(winningDelta, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_adjustments"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(winningDelta, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

    [Fact]
    public void Concurrent_independent_stock_adjustments_reconcile_mixed_increases_and_decreases()
    {
        WithDatabase((database, _, manager) =>
        {
            var service = new InventoryService(database, manager);
            var stockBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var requests = new[]
            {
                (Delta: 3, Key: "stage61-concurrent-adjust-mixed-increase"),
                (Delta: -2, Key: "stage61-concurrent-adjust-mixed-decrease")
            };
            using var gate = new Barrier(2);

            var attempts = requests.Select(request => Task.Run(() =>
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(15)))
                    return (Succeeded: false, Error: (Exception?)new TimeoutException("Mixed stock adjustment start gate timed out."));
                try
                {
                    service.AdjustStock(1, request.Delta, "افزایش و کاهش هم‌زمان", request.Key);
                    return (Succeeded: true, Error: (Exception?)null);
                }
                catch (Exception error) { return (Succeeded: false, Error: error); }
            })).ToArray();

            var outcomes = Task.WhenAll(attempts).GetAwaiter().GetResult();
            Assert.All(outcomes, outcome => Assert.Null(outcome.Error));
            Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded));
            Assert.Equal(stockBefore + 1, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE quantity_delta=3"));
            Assert.Equal(1L, Scalar(database, "SELECT COUNT(*) FROM stock_adjustments WHERE quantity_delta=-2"));
            Assert.Equal(1L, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_adjustments"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(1L, Scalar(database, "SELECT COALESCE(SUM(quantity_delta),0) FROM stock_movements WHERE movement_type='adjustment'"));
            Assert.Equal(2L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='stock_adjusted'"));
        });
    }

}
