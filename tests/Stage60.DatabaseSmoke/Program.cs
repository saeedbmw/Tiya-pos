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
            "customer_ledger", "open_carts", "recovery_cache", "sales_returns",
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
    Console.WriteLine("SCOPE | database, sale and payment service integration tests; WPF UI and physical card-terminal authorization are not exercised.");
}
finally
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
    try { Directory.Delete(root, recursive: true); } catch { /* SQLite may briefly retain file handles on Windows. */ }
}
