using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class InventoryPurchaseRecoveryTests
{
    private sealed record PurchaseDraft(long? SupplierId, string? InvoiceNumber, string? Note, PurchaseLineInput[] Lines, string OperationKey);

    [Fact]
    public void Purchase_draft_checkpoint_restores_supplier_invoice_lines_and_operation_key_after_restart()
    {
        WithDatabase((database, manager) =>
        {
            var supplierId = new InventoryService(database, manager).AddSupplier("تأمین‌کننده بازیابی", "09120000000", "یادداشت تأمین‌کننده");
            var draft = new PurchaseDraft(supplierId, "INV-RECOVERY-001", "رسید نیمه‌تمام",
                [new PurchaseLineInput(1, 2, 125000), new PurchaseLineInput(2, 1, 98000)], "purchase-recovery-operation-001");
            var cacheKey = $"inventory-draft-user-{manager.UserId}";
            new RecoveryCacheService(database).Save(cacheKey, "inventory-workflow", draft);

            var restartedCache = new RecoveryCacheService(database);
            var snapshot = Assert.IsType<RecoverySnapshot>(restartedCache.Get(cacheKey));
            var restored = Assert.IsType<PurchaseDraft>(restartedCache.Deserialize<PurchaseDraft>(snapshot));
            Assert.Equal(supplierId, restored.SupplierId);
            Assert.Equal("INV-RECOVERY-001", restored.InvoiceNumber);
            Assert.Equal("رسید نیمه‌تمام", restored.Note);
            Assert.Equal(draft.Lines, restored.Lines);
            Assert.Equal(draft.OperationKey, restored.OperationKey);
        });
    }

    [Fact]
    public void Purchase_draft_checkpoint_keeps_latest_complete_lines_and_original_idempotency_key()
    {
        WithDatabase((database, manager) =>
        {
            var supplierId = new InventoryService(database, manager).AddSupplier("تأمین‌کننده ویرایش پیش‌نویس", null, null);
            var cacheKey = $"inventory-draft-user-{manager.UserId}";
            const string operationKey = "purchase-recovery-stable-key";
            var cache = new RecoveryCacheService(database);
            cache.Save(cacheKey, "inventory-workflow",
                new PurchaseDraft(supplierId, "INV-DRAFT-OLD", "نسخه اول", [new PurchaseLineInput(1, 1, 1000)], operationKey));
            var latest = new PurchaseDraft(supplierId, "INV-DRAFT-LATEST", "نسخه نهایی",
                [new PurchaseLineInput(1, 3, 1200), new PurchaseLineInput(2, 2, 800)], operationKey);
            cache.Save(cacheKey, "inventory-workflow", latest);

            var restartedCache = new RecoveryCacheService(database);
            var restored = restartedCache.Deserialize<PurchaseDraft>(Assert.IsType<RecoverySnapshot>(restartedCache.Get(cacheKey)));
            AssertPurchaseDraftEqual(latest, restored);
            Assert.Equal(operationKey, restored!.OperationKey);
            Assert.Equal(2, restored.Lines.Length);
        });
    }

    [Fact]
    public void Recovered_purchase_commits_once_and_clears_only_its_completed_draft()
    {
        WithDatabase((database, manager) =>
        {
            var inventory = new InventoryService(database, manager);
            var supplierId = inventory.AddSupplier("تأمین‌کننده خرید بازیابی", null, null);
            var cacheKey = $"inventory-draft-user-{manager.UserId}";
            const string operationKey = "purchase-recovery-commit-once";
            var draft = new PurchaseDraft(supplierId, "INV-RECOVERY-COMMIT", "خرید بازیابی‌شده",
                [new PurchaseLineInput(1, 2, 1200), new PurchaseLineInput(2, 1, 3000)], operationKey);
            var cache = new RecoveryCacheService(database);
            cache.Save(cacheKey, "inventory-workflow", draft);
            cache.Save("inventory-draft-user-other", "inventory-workflow",
                new PurchaseDraft(null, null, "پیش‌نویس دیگر", [new PurchaseLineInput(3, 1, 500)], "other-user-key"));

            var restartedCache = new RecoveryCacheService(database);
            var restored = restartedCache.Deserialize<PurchaseDraft>(Assert.IsType<RecoverySnapshot>(restartedCache.Get(cacheKey)))!;
            var stockOneBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");
            var stockTwoBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2");
            var receiptId = inventory.ReceivePurchase(restored.SupplierId, restored.InvoiceNumber, restored.Lines, restored.Note, restored.OperationKey);
            var replayedReceiptId = inventory.ReceivePurchase(restored.SupplierId, restored.InvoiceNumber, restored.Lines, restored.Note, restored.OperationKey);

            Assert.Equal(receiptId, replayedReceiptId);
            Assert.Equal(stockOneBefore + 2, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(stockTwoBefore + 1, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipts WHERE id={receiptId}"));
            Assert.Equal(2L, Scalar(database, $"SELECT COUNT(*) FROM purchase_receipt_lines WHERE receipt_id={receiptId}"));
            Assert.Equal(5400L, Scalar(database, $"SELECT amount_toman FROM supplier_ledger WHERE receipt_id={receiptId}"));
            Assert.Equal(2L, Scalar(database, $"SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase' AND reference_id={receiptId}"));
            Assert.Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM audit_log WHERE action='purchase_received' AND entity_id='{receiptId}'"));
            Assert.True(restartedCache.ClearIfMatches(cacheKey, "inventory-workflow", restored));
            Assert.Null(restartedCache.Get(cacheKey));
            Assert.NotNull(restartedCache.Get("inventory-draft-user-other"));
        });
    }

    [Fact]
    public void Failed_recovered_purchase_keeps_draft_and_rolls_back_all_receipt_stock_and_ledger_writes()
    {
        WithDatabase((database, manager) =>
        {
            var inventory = new InventoryService(database, manager);
            var supplierId = inventory.AddSupplier("تأمین‌کننده خرید ناموفق", null, null);
            Execute(database, "UPDATE variants SET stock_quantity=2147483647 WHERE id=2");
            var cacheKey = $"inventory-draft-user-{manager.UserId}";
            var draft = new PurchaseDraft(supplierId, "INV-RECOVERY-ROLLBACK", "خرید باید باقی بماند",
                [new PurchaseLineInput(1, 1, 1000), new PurchaseLineInput(2, 1, 2000)], "purchase-recovery-rollback");
            var cache = new RecoveryCacheService(database);
            cache.Save(cacheKey, "inventory-workflow", draft);
            var restartedCache = new RecoveryCacheService(database);
            var restored = restartedCache.Deserialize<PurchaseDraft>(Assert.IsType<RecoverySnapshot>(restartedCache.Get(cacheKey)))!;
            var stockOneBefore = Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1");

            Assert.Throws<InvalidOperationException>(() => inventory.ReceivePurchase(restored.SupplierId, restored.InvoiceNumber, restored.Lines, restored.Note, restored.OperationKey));
            Assert.Equal(stockOneBefore, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1"));
            Assert.Equal(2147483647L, Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipts WHERE operation_key='purchase-recovery-rollback'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM purchase_receipt_lines"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM supplier_ledger WHERE entry_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE reference_type='purchase'"));
            Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='purchase_received'"));
            AssertPurchaseDraftEqual(draft, restartedCache.Deserialize<PurchaseDraft>(Assert.IsType<RecoverySnapshot>(restartedCache.Get(cacheKey))));
        });
    }

    [Fact]
    public void Stale_purchase_checkpoint_cleanup_cannot_delete_a_newer_draft_for_the_same_inventory_window()
    {
        WithDatabase((database, manager) =>
        {
            var supplierId = new InventoryService(database, manager).AddSupplier("تأمین‌کننده نسخه جدید", null, null);
            var cache = new RecoveryCacheService(database);
            var cacheKey = $"inventory-draft-user-{manager.UserId}";
            var stale = new PurchaseDraft(supplierId, "INV-STALE", "نسخه قدیمی", [new PurchaseLineInput(1, 1, 1000)], "purchase-stale-key");
            var newer = new PurchaseDraft(supplierId, "INV-NEWER", "نسخه جدید",
                [new PurchaseLineInput(1, 2, 1500), new PurchaseLineInput(3, 1, 700)], "purchase-newer-key");
            cache.Save(cacheKey, "inventory-workflow", stale);
            cache.Save(cacheKey, "inventory-workflow", newer);

            Assert.False(cache.ClearIfMatches(cacheKey, "inventory-workflow", stale));
            var retained = cache.Deserialize<PurchaseDraft>(Assert.IsType<RecoverySnapshot>(cache.Get(cacheKey)));
            AssertPurchaseDraftEqual(newer, retained);
        });
    }

    private static void AssertPurchaseDraftEqual(PurchaseDraft expected, PurchaseDraft? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.SupplierId, actual!.SupplierId);
        Assert.Equal(expected.InvoiceNumber, actual.InvoiceNumber);
        Assert.Equal(expected.Note, actual.Note);
        Assert.Equal(expected.Lines, actual.Lines);
        Assert.Equal(expected.OperationKey, actual.OperationKey);
    }

    private static void WithDatabase(Action<PosDatabase, UserSession> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tiya-stage61-purchase-recovery-{Guid.NewGuid():N}.db");
        try
        {
            var database = new PosDatabase(path);
            database.Initialize();
            Execute(database, "INSERT INTO app_users(username,display_name,password_hash,role,is_active) VALUES('qa-purchase-manager','QA Purchase Manager','qa-only','manager',1)");
            action(database, LoadSession(database, "qa-purchase-manager"));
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

    private static void Execute(PosDatabase database, string sql)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
