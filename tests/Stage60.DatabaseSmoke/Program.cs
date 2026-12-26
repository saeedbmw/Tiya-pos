using Microsoft.Data.Sqlite;
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static long Scalar(PosDatabase database, string sql, params (string Name, object Value)[] parameters)
{
    using var db = database.OpenConnection();
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
    return Convert.ToInt64(cmd.ExecuteScalar());
}

static long Execute(PosDatabase database, string sql, params (string Name, object Value)[] parameters)
{
    using var db = database.OpenConnection();
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
    return cmd.ExecuteNonQuery();
}

static long CreateShift(PosDatabase database, long userId)
{
    using var db = database.OpenConnection();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO shift_sessions(user_id,opened_by,opening_cash_toman) VALUES($user,'qa-operator',100000); SELECT last_insert_rowid();";
    cmd.Parameters.AddWithValue("$user", userId);
    return Convert.ToInt64(cmd.ExecuteScalar());
}

static ProductVariant LoadVariant(PosDatabase database, long id)
{
    using var db = database.OpenConnection();
    using var cmd = db.CreateCommand();
    cmd.CommandText = """
        SELECT v.id,v.product_id,p.name,v.barcode,v.size,v.color,
               v.sale_price_toman,v.stock_quantity
        FROM variants v JOIN products p ON p.id=v.product_id WHERE v.id=$id
        """;
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    Require(r.Read(), $"Seed variant {id} not found.");
    return new ProductVariant(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        r.GetInt64(6), r.GetInt32(7));
}

static CartLine Line(ProductVariant variant, int quantity = 1) =>
    new() { Variant = variant, Quantity = quantity };

var root = Path.Combine(Path.GetTempPath(), "tiya-stage60-qa-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "qa.db"));
try
{
    var database = new PosDatabase();
    database.Initialize();
    database.Initialize(); // migrations and seeding must be safe to repeat

    using (var connection = database.OpenConnection())
    using (var command = connection.CreateCommand())
    {
        command.CommandText = "PRAGMA integrity_check;";
        Require(Convert.ToString(command.ExecuteScalar()) == "ok", "SQLite integrity_check did not return 'ok'.");
        command.CommandText = "PRAGMA foreign_keys;";
        Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "Foreign-key enforcement is disabled.");
        command.CommandText = "PRAGMA journal_mode;";
        Require(string.Equals(Convert.ToString(command.ExecuteScalar()), "wal", StringComparison.OrdinalIgnoreCase),
            "WAL journal mode was not enabled.");

        var requiredTables = new[]
        {
            "products", "variants", "sales", "sale_lines", "sale_payments",
            "stock_movements", "app_users", "shift_sessions", "customers",
            "customer_ledger", "open_carts", "recovery_cache", "manual_payment_recovery_approvals", "sales_returns",
            "sales_return_lines", "sales_exchange_lines", "return_settlements"
        };
        foreach (var table in requiredTables)
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$name", table);
            Require(Convert.ToInt64(command.ExecuteScalar()) == 1, $"Required table missing: {table}");
        }
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*) FROM products;";
        var productCount = Convert.ToInt64(command.ExecuteScalar());
        Require(productCount >= 5, $"Expected demo seed products; found {productCount}.");
        command.CommandText = "SELECT COUNT(*) FROM variants;";
        var variantCount = Convert.ToInt64(command.ExecuteScalar());
        Require(variantCount >= 5, $"Expected demo seed variants; found {variantCount}.");
        Console.WriteLine("PASS | SQLite initialize and repeat migration");
        Console.WriteLine("PASS | integrity_check = ok");
        Console.WriteLine("PASS | foreign_keys = ON");
        Console.WriteLine("PASS | journal_mode = WAL");
        Console.WriteLine($"PASS | required schema tables = {requiredTables.Length}");
        Console.WriteLine($"PASS | seeded products = {productCount}; variants = {variantCount}");
    }

    // Create an isolated QA operator and an open shift in the temporary database.
    var userId = Scalar(database,
        "INSERT INTO app_users(username,display_name,password_hash,role) VALUES('qa-operator','QA Operator','qa-only','seller'); SELECT last_insert_rowid();");
    var shiftId = CreateShift(database, userId);
    var managerId = Scalar(database,
        "INSERT INTO app_users(username,display_name,password_hash,role) VALUES('qa-manager','QA Manager','qa-only','manager'); SELECT last_insert_rowid();");
    var qaManager = new UserSession(managerId, "qa-manager", "QA Manager", "manager");
    var qaSeller = new UserSession(userId, "qa-operator", "QA Operator", "seller");
    var sales = new SalesService(database);

    // Cash sale: invoice, payment, stock decrement, movement and audit must commit together.
    var cashVariant = LoadVariant(database, 1);
    var cashStockBefore = cashVariant.StockQuantity;
    var cashInvoice = sales.CommitSale([Line(cashVariant)], 0,
        [new PaymentAllocation("نقدی", cashVariant.SalePriceToman)], "qa-cash-001",
        shiftId: shiftId, createdBy: "qa-operator");
    Require(Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-cash-001' AND invoice_number=$invoice",
        ("$invoice", cashInvoice)) == 1, "Cash sale header was not committed.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='qa-cash-001' AND p.method='نقدی' AND p.amount_toman=$amount",
        ("$amount", cashVariant.SalePriceToman)) == 1, "Cash payment was not recorded.");
    Require(Scalar(database, "SELECT stock_quantity FROM variants WHERE id=1") == cashStockBefore - 1,
        "Cash sale did not decrement stock exactly once.");
    Require(Scalar(database, "SELECT COUNT(*) FROM stock_movements m JOIN sales s ON s.id=m.reference_id WHERE s.operation_key='qa-cash-001' AND m.movement_type='sale' AND m.quantity_delta=-1") == 1,
        "Cash sale stock movement is missing.");
    Require(Scalar(database, "SELECT COUNT(*) FROM audit_log a JOIN sales s ON a.entity_id=CAST(s.id AS TEXT) WHERE s.operation_key='qa-cash-001' AND a.actor='qa-operator' AND a.action='sale.created' AND a.entity_type='sale'") == 1,
        "Cash sale audit entry is missing.");
    Console.WriteLine("PASS | cash sale, invoice, payment, stock movement and audit transaction");

    // Mixed payment retry must be idempotent even if allocation order changes and the shift closes.
    var mixedVariant = LoadVariant(database, 2);
    var mixedPrice = mixedVariant.SalePriceToman;
    var cashPart = mixedPrice / 2;
    var cardPart = mixedPrice - cashPart;
    var mixedPayments = new[] { new PaymentAllocation("نقدی", cashPart), new PaymentAllocation("کارتخوان", cardPart) };
    var mixedInvoice = sales.CommitSale([Line(mixedVariant)], 0, mixedPayments, "qa-mixed-001",
        shiftId: shiftId, createdBy: "qa-operator");
    Execute(database, "UPDATE shift_sessions SET status='closed',closed_by='qa-operator',closed_at=CURRENT_TIMESTAMP WHERE id=$id",
        ("$id", shiftId));
    var replayInvoice = sales.CommitSale([Line(mixedVariant)], 0,
        [new PaymentAllocation("کارتخوان", cardPart), new PaymentAllocation("نقدی", cashPart)],
        "qa-mixed-001", shiftId: shiftId, createdBy: "qa-operator");
    Require(replayInvoice == mixedInvoice, "Idempotent retry did not return the original invoice.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-mixed-001'") == 1,
        "Idempotent retry created a duplicate sale.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='qa-mixed-001'") == 2,
        "Mixed payment allocations were duplicated or lost.");
    Require(Scalar(database, "SELECT stock_quantity FROM variants WHERE id=2") == mixedVariant.StockQuantity - 1,
        "Idempotent retry decremented stock more than once.");
    Console.WriteLine("PASS | mixed cash/card payment and order-independent retry after shift close");

    // Credit sale requires an active customer and creates exactly one ledger debt.
    var creditShift = CreateShift(database, userId);
    Execute(database, "INSERT INTO customers(mobile,full_name) VALUES('09000000001','QA Customer')");
    var customerId = Scalar(database, "SELECT id FROM customers WHERE mobile='09000000001'");
    var creditVariant = LoadVariant(database, 3);
    var creditInvoice = sales.CommitSale([Line(creditVariant)], 0,
        [new PaymentAllocation("نسیه", creditVariant.SalePriceToman)], "qa-credit-001",
        customerId: customerId, shiftId: creditShift, createdBy: "qa-operator");
    Require(!string.IsNullOrWhiteSpace(creditInvoice), "Credit invoice was not returned.");
    Require(Scalar(database, "SELECT COUNT(*) FROM customer_ledger WHERE customer_id=$customer AND entry_type='debt' AND amount_toman=$amount",
        ("$customer", customerId), ("$amount", creditVariant.SalePriceToman)) == 1,
        "Credit sale did not create exactly one customer debt.");
    Console.WriteLine("PASS | customer credit sale and ledger debt");

    // Insufficient stock must roll back the header, payments, movements and all other writes.
    Execute(database, "UPDATE variants SET stock_quantity=0 WHERE id=4");
    var noStockVariant = LoadVariant(database, 4);
    var rejectedForStock = false;
    try
    {
        sales.CommitSale([Line(noStockVariant)], 0,
            [new PaymentAllocation("نقدی", noStockVariant.SalePriceToman)], "qa-no-stock-001",
            shiftId: creditShift, createdBy: "qa-operator");
    }
    catch (InvalidOperationException) { rejectedForStock = true; }
    Require(rejectedForStock, "Insufficient-stock sale was not rejected.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-no-stock-001'") == 0,
        "Failed stock validation left a sale header behind.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key='qa-no-stock-001'") == 0,
        "Failed stock validation left payment rows behind.");
    Require(Scalar(database, "SELECT COUNT(*) FROM stock_movements WHERE variant_id=4 AND movement_type='sale'") == 0,
        "Failed stock validation left a stock movement behind.");
    Console.WriteLine("PASS | insufficient stock rejection and full transaction rollback");

    // Invalid payment totals and new sales against a closed shift must be rejected.
    var invalidTotalRejected = false;
    try
    {
        sales.CommitSale([Line(LoadVariant(database, 5))], 0,
            [new PaymentAllocation("نقدی", 1)], "qa-invalid-total-001",
            shiftId: creditShift, createdBy: "qa-operator");
    }
    catch (InvalidOperationException) { invalidTotalRejected = true; }
    Require(invalidTotalRejected && Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-invalid-total-001'") == 0,
        "Invalid payment total was not rejected before persistence.");

    var zeroAllocationRejected = false;
    try
    {
        var v = LoadVariant(database, 5);
        sales.CommitSale([Line(v)], 0,
            [new PaymentAllocation("نقدی", v.SalePriceToman), new PaymentAllocation("نسیه", 0)],
            "qa-zero-allocation-001", shiftId: creditShift, createdBy: "qa-operator");
    }
    catch (InvalidOperationException) { zeroAllocationRejected = true; }
    Require(zeroAllocationRejected
        && Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-zero-allocation-001'") == 0,
        "A zero-value payment allocation was accepted or persisted.");

    var negativeAllocationRejected = false;
    try
    {
        var v = LoadVariant(database, 5);
        sales.CommitSale([Line(v)], 0,
            [new PaymentAllocation("نقدی", v.SalePriceToman + 1), new PaymentAllocation("نسیه", -1)],
            "qa-negative-allocation-001", shiftId: creditShift, createdBy: "qa-operator");
    }
    catch (InvalidOperationException) { negativeAllocationRejected = true; }
    Require(negativeAllocationRejected
        && Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-negative-allocation-001'") == 0,
        "A negative payment allocation was accepted or persisted.");
    Console.WriteLine("PASS | zero and negative payment allocation rejection");

    Execute(database, "UPDATE shift_sessions SET status='closed',closed_by='qa-operator',closed_at=CURRENT_TIMESTAMP WHERE id=$id",
        ("$id", creditShift));
    var closedShiftRejected = false;
    try
    {
        var v = LoadVariant(database, 5);
        sales.CommitSale([Line(v)], 0, [new PaymentAllocation("نقدی", v.SalePriceToman)],
            "qa-closed-shift-001", shiftId: creditShift, createdBy: "qa-operator");
    }
    catch (InvalidOperationException) { closedShiftRejected = true; }
    Require(closedShiftRejected && Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key='qa-closed-shift-001'") == 0,
        "A new sale was accepted against a closed shift.");
    Console.WriteLine("PASS | invalid payment total and closed-shift rejection");
    Require(SalesRecoveryManualPaymentPolicy.RequiresManagerReviewAfterRecovery(true),
        "A recovered manual-payment attempt was not forced into manager review.");
    Require(!SalesRecoveryManualPaymentPolicy.RequiresManagerReviewAfterRecovery(false),
        "A recovery without a manual-payment attempt was incorrectly forced into manager review.");
    Console.WriteLine("PASS | recovered manual-payment attempts always require manager review");

    var manualPaymentCases = new (long? Amount, string? Reference, bool Expected, string Label)[]
    {
        (100, "AB12", true, "minimum reference length"),
        (100, new string('A', 64), true, "maximum reference length"),
        (100, "  AB-12  ", true, "surrounding whitespace is trimmed"),
        (null, "AB12", false, "missing amount"),
        (0, "AB12", false, "zero amount"),
        (-1, "AB12", false, "negative amount"),
        (100, null, false, "missing reference"),
        (100, "   ", false, "blank reference"),
        (100, "ABC", false, "reference shorter than minimum"),
        (100, new string('A', 65), false, "reference longer than maximum"),
        (100, "۱۲۳۴", false, "non-ASCII digits"),
        (100, "AB_12", false, "unsupported punctuation"),
        (100, "AB 12", false, "embedded whitespace")
    };
    foreach (var testCase in manualPaymentCases)
        Require(SalesRecoveryManualPaymentPolicy.IsValid(testCase.Amount, testCase.Reference) == testCase.Expected,
            $"Manual payment validation failed: {testCase.Label}.");
    Console.WriteLine($"PASS | manual payment recovery validation boundaries ({manualPaymentCases.Length} cases)");
    // Manager approval is immutable, tied to the exact snapshot, and does not post money or stock.
    var approvalVariant = LoadVariant(database, 1);
    var approvalStockBefore = approvalVariant.StockQuantity;
    var approvalCache = new RecoveryCacheService(database);
    const string approvalCacheKey = "qa-manual-payment-recovery-approval";
    const string approvalOperationKey = "qa-manual-payment-recovery-operation";
    var approvalPayload = new
    {
        Lines = new[] { new { VariantId = approvalVariant.Id, Quantity = 1, UnitPriceToman = approvalVariant.SalePriceToman } },
        DiscountToman = 0L,
        OperationKey = approvalOperationKey,
        CustomerId = (long?)null,
        PendingManualReference = "SELLER-1234",
        PendingManualAmount = approvalVariant.SalePriceToman,
        Recovery = (SaleRecoveryContext?)null,
        PendingManualPayments = new[] { new PaymentAllocation("کارتخوان", approvalVariant.SalePriceToman) }
    };
    approvalCache.Save(approvalCacheKey, "sales-cart", approvalPayload);
    var approvalSnapshot = approvalCache.Get(approvalCacheKey)!;
    var manualApprovalService = new ManualPaymentRecoveryService(database);
    var sellerDenied = false;
    try { manualApprovalService.Approve(qaSeller, approvalSnapshot, "SELLER-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد."); }
    catch (UnauthorizedAccessException) { sellerDenied = true; }
    Require(sellerDenied, "A seller was able to approve recovered manual-card payment evidence.");
    var approvedPayment = manualApprovalService.Approve(qaManager, approvalSnapshot, "BANK-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد.");
    Require(approvedPayment.BankReference == "BANK-1234" && approvedPayment.CardAmountToman == approvalVariant.SalePriceToman,
        "Manager approval did not preserve the manager-verified receipt reference and amount.");
    Require(approvedPayment.Payments.Count == 1 && approvedPayment.Payments[0].Method == "کارتخوان"
        && approvedPayment.Payments[0].AmountToman == approvalVariant.SalePriceToman,
        "Manager approval did not preserve the exact original payment allocation.");
    Require(manualApprovalService.GetApproval(approvalSnapshot)?.ManagerUserId == managerId,
        "Manager approval could not be reloaded from durable storage.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key=$op", ("$op", approvalOperationKey)) == 0,
        "Manager approval unexpectedly created a sale.");
    Require(Scalar(database, "SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key=$op", ("$op", approvalOperationKey)) == 0,
        "Manager approval unexpectedly created manual-card sale evidence.");
    Require(LoadVariant(database, approvalVariant.Id).StockQuantity == approvalStockBefore,
        "Manager approval unexpectedly changed stock.");
    Require(Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='manual_payment_recovery_approved' AND entity_id=$key",
        ("$key", approvalCacheKey)) == 1, "Manager approval audit entry was not written.");
    var immutableApproval = false;
    try { Execute(database, "UPDATE manual_payment_recovery_approvals SET review_note='tampered' WHERE cache_key=$key", ("$key", approvalCacheKey)); }
    catch (SqliteException) { immutableApproval = true; }
    Require(immutableApproval, "Manager approval audit was mutable.");
    var staleApproval = false;
    approvalCache.Save(approvalCacheKey, "sales-cart", approvalPayload);
    try { manualApprovalService.Approve(qaManager, approvalSnapshot, "BANK-1234", "رسید فیزیکی و مبلغ پرداخت بررسی شد."); }
    catch (InvalidOperationException) { staleApproval = true; }
    Require(staleApproval, "A stale recovery snapshot was approved.");
    const string insufficientStockKey = "qa-manual-payment-insufficient-stock";
    var impossibleQuantity = approvalStockBefore + 1;
    var impossibleTotal = checked(approvalVariant.SalePriceToman * impossibleQuantity);
    approvalCache.Save(insufficientStockKey, "sales-cart", new
    {
        Lines = new[] { new { VariantId = approvalVariant.Id, Quantity = impossibleQuantity, UnitPriceToman = approvalVariant.SalePriceToman } },
        DiscountToman = 0L,
        OperationKey = "qa-manual-payment-insufficient-stock-op",
        CustomerId = (long?)null,
        PendingManualReference = "SELLER-5678",
        PendingManualAmount = impossibleTotal,
        Recovery = (SaleRecoveryContext?)null,
        PendingManualPayments = new[] { new PaymentAllocation("کارتخوان", impossibleTotal) }
    });
    var insufficientStockSnapshot = approvalCache.Get(insufficientStockKey)!;
    var insufficientStockRejected = false;
    try { manualApprovalService.Approve(qaManager, insufficientStockSnapshot, "BANK-5678", "رسید فیزیکی و اقلام پرداخت بررسی شدند."); }
    catch (InvalidOperationException) { insufficientStockRejected = true; }
    Require(insufficientStockRejected && Scalar(database,
        "SELECT COUNT(*) FROM manual_payment_recovery_approvals WHERE cache_key=$key", ("$key", insufficientStockKey)) == 0,
        "Manager approval was accepted despite insufficient stock.");

    const string mismatchedPaymentKey = "qa-manual-payment-mismatch";
    approvalCache.Save(mismatchedPaymentKey, "sales-cart", new
    {
        Lines = new[] { new { VariantId = approvalVariant.Id, Quantity = 1, UnitPriceToman = approvalVariant.SalePriceToman } },
        DiscountToman = 0L,
        OperationKey = "qa-manual-payment-mismatch-op",
        CustomerId = (long?)null,
        PendingManualReference = "SELLER-9012",
        PendingManualAmount = approvalVariant.SalePriceToman,
        Recovery = (SaleRecoveryContext?)null,
        PendingManualPayments = new[] { new PaymentAllocation("کارتخوان", approvalVariant.SalePriceToman - 1) }
    });
    var mismatchSnapshot = approvalCache.Get(mismatchedPaymentKey)!;
    var mismatchedPaymentRejected = false;
    try { manualApprovalService.Approve(qaManager, mismatchSnapshot, "BANK-9012", "رسید فیزیکی و اقلام پرداخت بررسی شدند."); }
    catch (InvalidOperationException) { mismatchedPaymentRejected = true; }
    Require(mismatchedPaymentRejected && Scalar(database,
        "SELECT COUNT(*) FROM manual_payment_recovery_approvals WHERE cache_key=$key", ("$key", mismatchedPaymentKey)) == 0,
        "Manager approval accepted a payment allocation that did not match the invoice total.");

    Console.WriteLine("PASS | manager-only immutable manual payment recovery approval");
    Console.WriteLine("PASS | approval preserves exact payment split and creates no sale/payment/stock mutation");
    Console.WriteLine("PASS | stale snapshot approval rejected");
    var reservedReferenceRejected = false;
    try
    {
        sales.CommitManualCardSale([Line(approvalVariant)], 0,
            [new PaymentAllocation("کارتخوان", approvalVariant.SalePriceToman)],
            "qa-competing-manual-payment", "BANK-1234", null, shiftId, "qa-operator");
    }
    catch (InvalidOperationException) { reservedReferenceRejected = true; }
    Require(reservedReferenceRejected && Scalar(database,
        "SELECT COUNT(*) FROM sales WHERE operation_key='qa-competing-manual-payment'") == 0,
        "A competing sale reused a manager-reserved recovery reference.");
    var finalizedInvoice = sales.CommitManualCardSale(
        [Line(approvalVariant)], 0, approvedPayment.Payments, approvedPayment.OperationKey,
        approvedPayment.BankReference, null, shiftId, "qa-operator", approvedPayment.RecoveryContext);
    Require(Scalar(database, "SELECT COUNT(*) FROM sales WHERE operation_key=$op AND invoice_number=$invoice",
        ("$op", approvalOperationKey), ("$invoice", finalizedInvoice)) == 1,
        "Manager-approved recovered sale was not finalized with its original operation key.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sale_payments p JOIN sales s ON s.id=p.sale_id WHERE s.operation_key=$op AND p.method='کارتخوان' AND p.amount_toman=$amount AND p.status='ثبت_دستی_بدون_تأیید_دستگاه'",
        ("$op", approvalOperationKey), ("$amount", approvalVariant.SalePriceToman)) == 1,
        "Finalized recovery did not preserve the original manual card payment.");
    Require(Scalar(database, "SELECT COUNT(*) FROM sale_recovery_audit a JOIN sales s ON s.id=a.sale_id WHERE s.operation_key=$op AND a.tag='بازیابی' AND a.actor_user_id=$manager",
        ("$op", approvalOperationKey), ("$manager", managerId)) == 1,
        "Finalized recovery did not retain the manager approval attribution.");
    var stockAfterFinalization = LoadVariant(database, approvalVariant.Id).StockQuantity;
    Require(stockAfterFinalization == approvalStockBefore - 1, "Finalized recovery did not decrement stock exactly once.");
    var retryInvoice = sales.CommitManualCardSale(
        [Line(approvalVariant)], 0, approvedPayment.Payments, approvedPayment.OperationKey,
        approvedPayment.BankReference, null, shiftId, "qa-operator", approvedPayment.RecoveryContext);
    Require(retryInvoice == finalizedInvoice, "Retry after manager approval did not return the same invoice.");
    Require(LoadVariant(database, approvalVariant.Id).StockQuantity == stockAfterFinalization,
        "Retry after manager approval decremented stock a second time.");
    Require(Scalar(database, "SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key=$op",
        ("$op", approvalOperationKey)) == 1, "Retry duplicated the manual card evidence.");
    Console.WriteLine("PASS | manager-approved recovery finalizes original sale and payment without a second card transaction");
    Console.WriteLine("PASS | finalization retry is idempotent and decrements stock once");




    // Manager recovery review notes must be append-only audit entries and must not mutate snapshots.
    var recovery = new RecoveryCacheService(database);
    const string recoveryKey = "qa-recovery-review-001";
    Require(recovery.TryReserve(recoveryKey, "sales-cart", new { marker = "pending-review" }),
        "A new recovery snapshot could not be reserved.");
    Require(!recovery.TryReserve(recoveryKey, "sales-cart", new { marker = "replacement-must-not-overwrite" }),
        "TryReserve overwrote an unresolved recovery snapshot.");
    var selectedSnapshot = recovery.Get(recoveryKey)
        ?? throw new InvalidOperationException("Reserved recovery snapshot could not be read.");
    var manager = new UserSession(99, "qa-manager", "QA Manager", "manager");
    var seller = new UserSession(userId, "qa-operator", "QA Operator", "seller");

    var sellerDenied = false;
    try { new RecoveryReviewService(database).RecordReviewNote(seller, selectedSnapshot, "بررسی توسط فروشنده"); }
    catch (UnauthorizedAccessException) { sellerDenied = true; }
    Require(sellerDenied, "A seller was allowed to append a manager recovery review note.");
    Require(Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='recovery_review_note' AND entity_id=$key",
        ("$key", recoveryKey)) == 0, "Unauthorized recovery review created an audit row.");

    var shortNoteRejected = false;
    try { new RecoveryReviewService(database).RecordReviewNote(manager, selectedSnapshot, "کوتاه"); }
    catch (ArgumentException) { shortNoteRejected = true; }
    Require(shortNoteRejected, "A too-short manager review note was accepted.");

    const string reviewNote = "رسید و اقلام برای بررسی مدیر تطبیق داده شد";
    new RecoveryReviewService(database).RecordReviewNote(manager, selectedSnapshot, reviewNote);
    Require(Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='recovery_review_note' AND entity_type='recovery_snapshot' AND entity_id=$key AND actor='qa-manager'",
        ("$key", recoveryKey)) == 1, "Manager recovery review note was not audited exactly once.");
    using (var auditDb = database.OpenConnection())
    using (var auditCommand = auditDb.CreateCommand())
    {
        auditCommand.CommandText = "SELECT details_json FROM audit_log WHERE action='recovery_review_note' AND entity_id=$key";
        auditCommand.Parameters.AddWithValue("$key", recoveryKey);
        var details = Convert.ToString(auditCommand.ExecuteScalar()) ?? "";
        Require(details.Contains(reviewNote, StringComparison.Ordinal)
            && details.Contains("note_only_snapshot_unchanged", StringComparison.Ordinal),
            "Recovery review audit details do not describe the non-mutating note.");
    }
    var afterReview = recovery.Get(recoveryKey)
        ?? throw new InvalidOperationException("Manager review unexpectedly removed the recovery snapshot.");
    Require(afterReview.PayloadJson == selectedSnapshot.PayloadJson
        && afterReview.UpdatedAtStorage == selectedSnapshot.UpdatedAtStorage,
        "Manager review changed the durable recovery snapshot.");
    var staleSnapshot = selectedSnapshot with { PayloadJson = selectedSnapshot.PayloadJson + " " };
    var staleReviewRejected = false;
    try { new RecoveryReviewService(database).RecordReviewNote(manager, staleSnapshot, "یادداشت برای نسخه قدیمی"); }
    catch (InvalidOperationException) { staleReviewRejected = true; }
    Require(staleReviewRejected, "A stale recovery snapshot was accepted for manager review.");

    Execute(database, """
        CREATE TRIGGER qa_recovery_review_audit_fail
        BEFORE INSERT ON audit_log
        WHEN NEW.action='recovery_review_note'
        BEGIN SELECT RAISE(ABORT, 'qa forced audit failure'); END
        """);
    var auditFailureRolledBack = false;
    try { new RecoveryReviewService(database).RecordReviewNote(manager, afterReview, "یادداشت برای آزمون rollback"); }
    catch (SqliteException) { auditFailureRolledBack = true; }
    Execute(database, "DROP TRIGGER qa_recovery_review_audit_fail");
    Require(auditFailureRolledBack, "Forced audit insert failure did not propagate.");
    Require(Scalar(database, "SELECT COUNT(*) FROM audit_log WHERE action='recovery_review_note' AND entity_id=$key",
        ("$key", recoveryKey)) == 1, "Failed audit insert left a partial review entry.");
    Require(recovery.Get(recoveryKey)?.PayloadJson == selectedSnapshot.PayloadJson,
        "Audit failure changed or removed the recovery snapshot.");
    Require(recovery.ClearIfMatches(staleSnapshot) == false,
        "Stale snapshot was allowed to clear a newer recovery record.");
    Require(recovery.ClearIfMatches(afterReview),
        "The exact reviewed snapshot could not be cleared by its matching snapshot.");
    Require(recovery.Get(recoveryKey) is null, "Matching recovery snapshot was not cleared.");
    Console.WriteLine("PASS | recovery reservation is non-overwriting and manager review is authorized, audited, transactional and snapshot-preserving");
    Require(Scalar(database, "SELECT COUNT(*) FROM pragma_index_list('verified_card_sale_evidence') WHERE name='ux_verified_card_reference_nocase' AND \"unique\"=1") == 1, "Verified evidence NOCASE index missing.");
    Require(Scalar(database, "SELECT COUNT(*) FROM pragma_index_list('manual_card_sale_evidence') WHERE name='ux_manual_card_reference_nocase' AND \"unique\"=1") == 1, "Manual evidence NOCASE index missing.");
    var firstSale = Scalar(database, "SELECT id FROM sales ORDER BY id LIMIT 1");
    var secondSale = Scalar(database, "SELECT id FROM sales WHERE id<>$id ORDER BY id LIMIT 1", ("$id", firstSale));
    const string migrationRef = "QA-MIGRATION-CASE-REF";
    Execute(database, "INSERT INTO verified_card_sale_evidence(sale_id,operation_key,provider_transaction_id,amount_toman) VALUES($id,'qa-migration-verified',$ref,1)", ("$id", firstSale), ("$ref", migrationRef));
    var crossInsertRejected = false;
    try { Execute(database, "INSERT INTO manual_card_sale_evidence(sale_id,operation_key,bank_reference,amount_toman,recorded_by) VALUES($id,'qa-migration-manual',$ref,1,'qa')", ("$id", secondSale), ("$ref", migrationRef.ToLowerInvariant())); }
    catch (SqliteException) { crossInsertRejected = true; }
    Require(crossInsertRejected, "Database accepted cross-table duplicate reference.");
    Execute(database, "DROP TRIGGER guard_manual_card_reference_cross_insert; DROP TRIGGER guard_manual_card_reference_cross_update; DROP TRIGGER guard_verified_card_reference_cross_insert; DROP TRIGGER guard_verified_card_reference_cross_update");
    Execute(database, "INSERT INTO manual_card_sale_evidence(sale_id,operation_key,bank_reference,amount_toman,recorded_by) VALUES($id,'qa-migration-manual',$ref,1,'qa')", ("$id", secondSale), ("$ref", migrationRef.ToLowerInvariant()));
    var ambiguousMigrationRejected = false;
    try { database.Initialize(); } catch (InvalidOperationException ex) when (ex.Message.Contains("Ambiguous card evidence", StringComparison.Ordinal)) { ambiguousMigrationRejected = true; }
    Require(ambiguousMigrationRejected, "Migration accepted cross-table case-variant evidence.");
    Require(Scalar(database, "SELECT COUNT(*) FROM verified_card_sale_evidence WHERE operation_key='qa-migration-verified'") == 1
        && Scalar(database, "SELECT COUNT(*) FROM manual_card_sale_evidence WHERE operation_key='qa-migration-manual'") == 1, "Migration deleted ambiguous evidence.");
    Execute(database, "DELETE FROM manual_card_sale_evidence WHERE operation_key='qa-migration-manual'; DELETE FROM verified_card_sale_evidence WHERE operation_key='qa-migration-verified'");
    database.Initialize();
    Console.WriteLine("PASS | card evidence migration is repeatable and rejects ambiguous legacy references without deleting records");
    Console.WriteLine("SCOPE | database, sale and payment service integration tests; WPF UI and physical card-terminal authorization are not exercised.");
}
finally
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
    try { Directory.Delete(root, recursive: true); } catch { /* SQLite may briefly retain file handles on Windows. */ }
}
