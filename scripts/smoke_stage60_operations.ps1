param([string]$Root = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$temp = Join-Path ([IO.Path]::GetTempPath()) ("tiya-operations-smoke-" + [guid]::NewGuid())
$old = $env:TIYA_DB_PATH
try {
    New-Item -ItemType Directory -Force $temp | Out-Null
    $env:TIYA_DB_PATH = Join-Path $temp 'operations.db'
    $project = (Join-Path $Root 'src/TiyaPos.Desktop/TiyaPos.Desktop.csproj').Replace('&','&amp;')
    @"
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
<ItemGroup><ProjectReference Include="$project" /></ItemGroup>
</Project>
"@ | Set-Content (Join-Path $temp 'OperationsSmoke.csproj')
    @'
using TiyaPos;
using TiyaPos.Models;
using TiyaPos.Services;

static void Require(bool value, string message)
{
    if (!value) throw new Exception(message);
}
static void Expect<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception(message);
}
static void RequirePdfPageSize(string path, double expectedWidth, double expectedHeight, string label)
{
    var pdfText = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));
    var match = System.Text.RegularExpressions.Regex.Match(pdfText,
        @"/MediaBox\s*\[\s*([0-9.]+)\s+([0-9.]+)\s+([0-9.]+)\s+([0-9.]+)\s*\]");
    Require(match.Success, label + " PDF does not expose a readable MediaBox.");
    var x0 = double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    var y0 = double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
    var x1 = double.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
    var y1 = double.Parse(match.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);
    Require(Math.Abs((x1 - x0) - expectedWidth) < 1.0 &&
            Math.Abs((y1 - y0) - expectedHeight) < 1.0,
        label + " PDF page dimensions were " + (x1 - x0) + " x " + (y1 - y0) +
        " pt; expected " + expectedWidth + " x " + expectedHeight + " pt.");
}
static long Scalar(PosDatabase db, string sql)
{
    using var c = db.OpenConnection();
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar());
}
static string ScalarText(PosDatabase db, string sql)
{
    using var c = db.OpenConnection();
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToString(cmd.ExecuteScalar()) ?? "";
}

if (args.Length > 0 && args[0] == "crash-child")
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", args[1]);
    var childDb = new PosDatabase();
    childDb.Initialize();
    new RecoveryCacheService(childDb).Save("crash-recovery-cart", "sales-cart",
        new { Lines = new[] { new { VariantId = 42L, Quantity = 1 } }, DiscountToman = 0L });
    using var childConnection = childDb.OpenConnection();
    using var childTransaction = childConnection.BeginTransaction();
    using var childCommand = childConnection.CreateCommand();
    childCommand.Transaction = childTransaction;
    childCommand.CommandText = "INSERT INTO products(name) VALUES('uncommitted-crash-row')";
    childCommand.ExecuteNonQuery();
    Console.WriteLine("CRASH_CHILD_READY");
    Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
    return;
}

var db = new PosDatabase();
db.Initialize();
var auth = new AuthService(db);
auth.CreateInitialManager("admin", "مدیر", "test-password-123");
var manager = auth.Authenticate("admin", "test-password-123").Session!;
Require(manager.IsManager, "Manager session not created.");

var settingsService = new StoreSettingsService(db);
var initialSettings = settingsService.Load();
settingsService.Save(initialSettings with
{
    CreditPaymentMethods = new[]
    {
        new CreditPaymentMethod("digipay", "دیجی‌پی", true, 0),
        new CreditPaymentMethod("snappay", "اسنپ‌پی", true, 1)
    }
}, manager.Username, initialSettings.Revision);
Require(settingsService.Load().CreditPaymentMethods.Count == 2, "Dynamic credit methods were not saved.");
var paperSettings = settingsService.Load();
Require(paperSettings.InvoicePaperSize == "A4", "Legacy/default invoice paper size is not A4.");
settingsService.Save(paperSettings with { InvoicePaperSize = "A5" }, manager.Username, paperSettings.Revision);
Require(settingsService.Load().InvoicePaperSize == "A5", "A5 invoice paper setting did not persist.");
var invalidPaperSettings = settingsService.Load();
Expect<ArgumentException>(() => settingsService.Save(invalidPaperSettings with { InvoicePaperSize = "Letter" }, manager.Username, invalidPaperSettings.Revision),
    "Unsupported invoice paper size was accepted.");
var resetPaperSettings = settingsService.Load();
settingsService.Save(resetPaperSettings with { InvoicePaperSize = "A4" }, manager.Username, resetPaperSettings.Revision);

var inventory = new InventoryService(db);
var supplierId = inventory.AddSupplier("تأمین‌کننده تست", "09120000001", "smoke");
var variantId = inventory.AddProduct("کالای آزمون عملیات", "تست", "TIYA-OPS-001", "۶ سال", "آبی", 1000, 400, 10, 3);
var purchaseLines = new[] { new PurchaseLineInput(variantId, 5, 500) };
var receiptId = inventory.ReceivePurchase(supplierId, "INV-OPS-001", purchaseLines, "خرید آزمون", "purchase-op-001", manager.Username);
Require(receiptId > 0, "Purchase receipt was not created.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 15, "Purchase did not increase stock.");
Require(inventory.SupplierBalance(supplierId) == 2500, "Supplier purchase balance is incorrect.");
var retryReceiptId = inventory.ReceivePurchase(supplierId, "INV-OPS-001", purchaseLines, "خرید آزمون", "purchase-op-001", manager.Username);
Require(retryReceiptId == receiptId && inventory.Search("TIYA-OPS-001").Single().Stock == 15, "Purchase retry duplicated stock.");
Expect<InvalidOperationException>(
    () => inventory.ReceivePurchase(supplierId, "INV-OPS-001", new[] { new PurchaseLineInput(variantId, 6, 500) }, "خرید آزمون", "purchase-op-001", manager.Username),
    "Purchase operation key accepted different content.");

inventory.RecordSupplierPayment(supplierId, 1000, "نقدی", null, null, null, "پرداخت بخشی", manager.Username);
Require(inventory.SupplierBalance(supplierId) == 1500, "Supplier payment balance is incorrect.");
Expect<InvalidOperationException>(
    () => inventory.RecordSupplierPayment(supplierId, 2000, "نقدی", null, null, null, "بیش از بدهی", manager.Username),
    "Supplier overpayment was accepted.");
Require(inventory.SupplierBalance(supplierId) == 1500, "Rejected supplier payment changed the balance.");

var shiftService = new ShiftService(db);
var shiftId = shiftService.OpenShift(manager, 10000, "شیفت آزمون");
Require(shiftService.GetOpenShiftId(manager.UserId) == shiftId, "Open shift was not found.");
var customerService = new CustomerService(db);
var customerId = customerService.Save("09120000002", "مشتری آزمون");
var row = inventory.Search("TIYA-OPS-001").Single();
var variant = new ProductVariant(row.VariantId, row.ProductId, row.ProductName, row.Barcode, row.Size, row.Color, row.SalePrice, row.Stock);
var sales = new SalesService(db);
var mixedLine = new CartLine { Variant = variant, Quantity = 2 };
var mixedPayments = new[] { new PaymentAllocation("نقدی", 900), new PaymentAllocation("کارتخوان", 1000) };
var saleCountBefore = Scalar(db, "SELECT COUNT(*) FROM sales");
var paymentsBeforeCardGuard = Scalar(db, "SELECT COUNT(*) FROM sale_payments");
var stockBeforeCardGuard = inventory.Search("TIYA-OPS-001").Single().Stock;
Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { mixedLine }, 100, mixedPayments, "sale-op-card-guard-001", customerId, shiftId, manager.Username),
    "Ordinary sale accepted card payment without evidence.");
Require(Scalar(db, "SELECT COUNT(*) FROM sales") == saleCountBefore, "Rejected card sale persisted an invoice.");
Require(Scalar(db, "SELECT COUNT(*) FROM sale_payments") == paymentsBeforeCardGuard, "Rejected card sale persisted payments.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == stockBeforeCardGuard, "Rejected card sale changed stock.");
Console.WriteLine("CARD EVIDENCE FAIL-CLOSED SMOKE PASSED");
var mixedInvoice = sales.CommitSale(new[] { mixedLine }, 100, mixedPayments, "sale-op-mixed-001", customerId, shiftId, manager.Username);
Require(!string.IsNullOrWhiteSpace(mixedInvoice), "Mixed-payment invoice was not returned.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 13, "Mixed sale did not reduce stock by two.");
Require(Scalar(db, "SELECT COUNT(*) FROM sale_payments") == 2, "Mixed sale did not persist both payment rows.");
Require(ScalarText(db, "SELECT status FROM sale_payments WHERE method='کارتخوان' ORDER BY id DESC LIMIT 1") == "ثبت_دستی_بدون_تأیید_دستگاه", "Card payment was incorrectly marked as device-confirmed.");

var replayInvoice = sales.CommitSale(new[] { mixedLine }, 100, mixedPayments, "sale-op-mixed-001", customerId, shiftId, manager.Username);
Require(replayInvoice == mixedInvoice, "Identical sale retry did not return the original invoice.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 13, "Sale retry reduced stock a second time.");
Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { mixedLine }, 100, new[] { new PaymentAllocation("نقدی", 800), new PaymentAllocation("کارتخوان", 1100) }, "sale-op-mixed-001", customerId, shiftId, manager.Username),
    "Sale operation key accepted different payment allocation.");
Require(Scalar(db, "SELECT COUNT(*) FROM sales") == saleCountBefore + 1, "Conflicting sale retry created another sale.");

var creditLine = new CartLine { Variant = variant, Quantity = 1 };
sales.CommitSale(new[] { creditLine }, 0, new[] { new PaymentAllocation("نسیه", 1000) }, "sale-op-credit-001", customerId, shiftId, manager.Username);
Require(customerService.Search().Single(x => x.Id == customerId).BalanceToman == 1000, "Customer debt was not recorded.");
customerService.ReceiveDebtPayment(customerId, 300, "نقدی", "تسویه بخشی", "customer-payment-001", manager);
customerService.AddDeposit(customerId, 300, "بیعانه", "customer-deposit-001", manager);
customerService.ApplyDepositToDebt(customerId, 200, "customer-deposit-apply-001", manager);
var customer = customerService.Search().Single(x => x.Id == customerId);
Require(customer.BalanceToman == 500 && customer.DepositToman == 100, "Customer debt/deposit ledger totals are incorrect.");
Require(customerService.GetStatement(customerId).Count >= 4, "Customer statement is incomplete.");

var cashLine = new CartLine { Variant = variant, Quantity = 1 };
sales.CommitSale(new[] { cashLine }, 0, new[] { new PaymentAllocation("نقدی", 1000) }, "sale-op-cash-001", customerId, shiftId, manager.Username);
var providerLine = new CartLine { Variant = variant, Quantity = 1 };
var providerPayments = new[] { new PaymentAllocation("دیجی‌پی", 600, "digipay"), new PaymentAllocation("اسنپ‌پی", 400, "snappay") };
var providerInvoice = sales.CommitSale(new[] { providerLine }, 0, providerPayments, "sale-op-provider-001", null, shiftId, manager.Username);
Require(!string.IsNullOrWhiteSpace(providerInvoice), "Credit-provider sale was not recorded.");
Require(ScalarText(db, "SELECT payment_method FROM sales WHERE operation_key='sale-op-provider-001'") == "اعتباری:اسنپ‌پی+اعتباری:دیجی‌پی", "Provider names were not preserved in the invoice header.");
Require(Scalar(db, "SELECT COUNT(*) FROM sale_payments WHERE provider_key IN ('digipay','snappay')") == 2, "Provider payment rows were not stored separately.");
Require(Scalar(db, "SELECT COUNT(*) FROM customer_ledger WHERE entry_type='debt'") == 1, "Credit-provider sale was incorrectly added to customer debt.");
Require(ScalarText(db, "SELECT status FROM sale_payments WHERE provider_key='digipay' ORDER BY id DESC LIMIT 1") == "ثبت_دستی_بدون_تأیید_سرویس", "Provider payment status is misleading.");
Require(sales.CommitSale(new[] { providerLine }, 0, providerPayments, "sale-op-provider-001", null, shiftId, manager.Username) == providerInvoice, "Provider payment retry did not return the original invoice.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 10, "Provider payment retry changed stock.");
Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { providerLine }, 0, new[] { new PaymentAllocation("دیجی‌پی", 500, "digipay"), new PaymentAllocation("اسنپ‌پی", 500, "snappay") }, "sale-op-provider-001", null, shiftId, manager.Username),
    "Provider sale operation key accepted different allocations.");

var beforeDisable = settingsService.Load();
settingsService.Save(beforeDisable with
{
    CreditPaymentMethods = beforeDisable.CreditPaymentMethods.Select(x => x.Key == "snappay" ? x with { Enabled = false } : x).ToArray()
}, manager.Username, beforeDisable.Revision);
Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { providerLine }, 0, new[] { new PaymentAllocation("اسنپ‌پی", 1000, "snappay") }, "sale-op-disabled-provider", null, shiftId, manager.Username),
    "Disabled credit provider was accepted.");
var afterDisable = settingsService.Load();
settingsService.Save(afterDisable with
{
    CreditPaymentMethods = afterDisable.CreditPaymentMethods.Select(x => x with { Enabled = true }).ToArray()
}, manager.Username, afterDisable.Revision);
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 10, "Rejected provider payment changed stock.");

var providerOnlySettings = settingsService.Load();
settingsService.Save(providerOnlySettings with { CashEnabled = false, CardEnabled = false, DebtEnabled = false }, manager.Username, providerOnlySettings.Revision);
Require(settingsService.Load().CreditPaymentMethods.All(x => x.Enabled), "Credit-provider-only payment configuration was not accepted.");
var restoreFixedMethods = settingsService.Load();
settingsService.Save(restoreFixedMethods with { CashEnabled = true, CardEnabled = true, DebtEnabled = true }, manager.Username, restoreFixedMethods.Revision);

Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { new CartLine { Variant = variant, Quantity = 1 } }, 0, new[] { new PaymentAllocation("نقدی", 999) }, "sale-op-invalid-payment", customerId, shiftId, manager.Username),
    "Mismatched payment total was accepted.");

var emptyStockVariantId = inventory.AddProduct("کالای بدون موجودی", "تست", "TIYA-OPS-002", "۷ سال", "مشکی", 700, 300, 0, 1);
var emptyRow = inventory.Search("TIYA-OPS-002").Single();
var emptyLine = new CartLine { Variant = new ProductVariant(emptyRow.VariantId, emptyRow.ProductId, emptyRow.ProductName, emptyRow.Barcode, emptyRow.Size, emptyRow.Color, emptyRow.SalePrice, emptyRow.Stock), Quantity = 1 };
var salesBeforeInsufficient = Scalar(db, "SELECT COUNT(*) FROM sales");
Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { emptyLine }, 0, new[] { new PaymentAllocation("نقدی", 700) }, "sale-op-insufficient-stock", null, shiftId, manager.Username),
    "Sale with insufficient stock was accepted.");
Require(Scalar(db, "SELECT COUNT(*) FROM sales") == salesBeforeInsufficient, "Failed sale left a partial sales record.");
Require(inventory.Search("TIYA-OPS-002").Single().Stock == 0, "Failed sale changed zero stock.");

Expect<InvalidOperationException>(
    () => sales.CommitSale(new[] { cashLine }, 0, new[] { new PaymentAllocation("نقدی", 1000) }, "sale-op-no-shift", customerId, null, manager.Username),
    "Sale without an open shift was accepted.");

inventory.AdjustStock(variantId, -1, "اصلاح شمارش", manager.Username);
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 9, "Manual stock adjustment failed.");
Expect<InvalidOperationException>(() => inventory.AdjustStock(variantId, -100, "کاهش نامعتبر", manager.Username), "Negative stock adjustment was accepted.");
Require(inventory.Search("TIYA-OPS-001").Single().Stock == 9, "Rejected stock adjustment changed stock.");

var stocktakeId = inventory.RecordStocktake(variantId, 8, "انبارگردانی آزمون", "stocktake-op-001", manager.Username);
Require(stocktakeId > 0 && inventory.Search("TIYA-OPS-001").Single().Stock == 8, "Stocktake did not set counted stock.");
Require(inventory.RecordStocktake(variantId, 8, "انبارگردانی آزمون", "stocktake-op-001", manager.Username) == stocktakeId, "Identical stocktake retry was not idempotent.");
inventory.MoveToDefective(variantId, 1, "پارگی لباس", manager.Username);
var afterDefective = inventory.Search("TIYA-OPS-001").Single();
Require(afterDefective.Stock == 7 && afterDefective.DefectiveStock == 1, "Defective transfer totals are incorrect.");
inventory.DisposeDefective(variantId, 1, "غیرقابل فروش", manager.Username);
var afterDispose = inventory.Search("TIYA-OPS-001").Single();
Require(afterDispose.Stock == 7 && afterDispose.DefectiveStock == 0, "Defective disposal totals are incorrect.");

inventory.AddProduct("کالای کم‌موجودی", "تست", "TIYA-OPS-003", "۵ سال", "سبز", 500, null, 2, 3);
var lowStock = new ReportsService(db).GetLowStock(manager);
Require(lowStock.Any(x => x.Name == "کالای کم‌موجودی" && x.Stock == 2), "Low-stock report missed a low-stock variant.");

var reports = new ReportsService(db);
reports.AddExpense(manager, "بسته‌بندی", 100, "نقدی", "هزینه آزمون");
shiftService.AddCashMovement(manager, shiftId, "cash_out", 200, "برداشت آزمون");
var snapshot = shiftService.GetSnapshot(shiftId)!;
Require(snapshot.CashSales == 1900 && snapshot.CardSales == 1000 && snapshot.CreditSales == 1000 && snapshot.ProviderCreditSales == 1000, "Shift payment breakdown is incorrect.");
Require(snapshot.ExpectedCash == 11700, "Expected shift cash calculation is incorrect.");
var close = shiftService.CloseShift(manager, shiftId, 11700, "بستن شیفت آزمون");
Require(close.ExpectedCash == 11700 && close.Difference == 0, "Shift close reconciliation is incorrect.");

var today = DateOnly.FromDateTime(DateTime.UtcNow);
var summary = reports.GetSummary(today, today, manager);
Require(summary.SalesCount == 4 && summary.GrossSales == 5000 && summary.Discounts == 100 && summary.NetSales == 4900, "Sales report totals are incorrect.");
Require(summary.Cash == 1900 && summary.Card == 1000 && summary.Credit == 1000 && summary.ProviderCredit == 1000, "Sales report payment totals are incorrect.");
Require(summary.EstimatedCost == 2500 && summary.EstimatedGrossProfit == 2400 && summary.Expenses == 100 && summary.EstimatedNetProfit == 2300, "Profit/loss report calculations are incorrect.");
Require(summary.CustomerDebt == 500 && summary.SupplierDebt == 1500, "Customer/supplier balances in report are incorrect.");
var top = reports.GetTopProducts(today, today, manager, 5);
Require(top.Any(x => x.Name == "کالای آزمون عملیات" && x.Quantity == 5), "Top-products report missed sold quantities.");

var sellerAuth = auth;
sellerAuth.CreateSeller(manager, "seller", "فروشنده", "seller-password-123");
var seller = sellerAuth.Authenticate("seller", "seller-password-123").Session!;
Expect<UnauthorizedAccessException>(() => reports.GetSummary(today, today, seller), "Seller accessed financial reports.");
Expect<UnauthorizedAccessException>(() => shiftService.ListRecentShifts(seller), "Seller accessed manager shift reports.");
Expect<UnauthorizedAccessException>(() => customerService.AddDeposit(customerId, 1, null, "seller-deposit-001", seller), "Seller performed customer financial operation.");

using (var integrity = db.OpenConnection())
{
    using var cmd = integrity.CreateCommand();
    cmd.CommandText = "PRAGMA integrity_check";
    Require(Convert.ToString(cmd.ExecuteScalar()) == "ok", "SQLite integrity_check failed after sales/inventory operations.");
}
Require(Scalar(db, "SELECT COUNT(*) FROM stock_movements WHERE variant_id=" + variantId) >= 6, "Stock movement history is incomplete.");

var recovery = new RecoveryCacheService(db);
Require(recovery.CheckpointInterval == TimeSpan.FromMinutes(5), "Recovery cache checkpoint interval is not five minutes.");
var recoveryPayload = new { Lines = new[] { new { VariantId = variantId, Quantity = 2 } }, DiscountToman = 100L };
Require(recovery.TryReserve("recovery-smoke-001", "sales-cart", recoveryPayload), "Recovery cache could not reserve a new operation.");
Require(!recovery.TryReserve("recovery-smoke-001", "sales-cart", recoveryPayload), "Recovery cache overwrote an unresolved operation reservation.");
var recoveredSnapshot = new RecoveryCacheService(new PosDatabase()).Get("recovery-smoke-001");
Require(recoveredSnapshot is not null && recoveredSnapshot.OperationType == "sales-cart", "Recovery cache snapshot did not persist across service/database instances.");
using (var recoveryJson = System.Text.Json.JsonDocument.Parse(recoveredSnapshot!.PayloadJson))
{
    Require(recoveryJson.RootElement.GetProperty("DiscountToman").GetInt64() == 100, "Recovery cache payload was not persisted correctly.");
}
Require(!recovery.ClearIfMatches("recovery-smoke-001", "sales-cart", new { Lines = new[] { new { VariantId = variantId, Quantity = 3 } }, DiscountToman = 100L }), "Recovery cache cleared a newer/different snapshot.");
Require(recovery.ClearIfMatches("recovery-smoke-001", "sales-cart", recoveryPayload), "Recovery cache did not clear the matching committed snapshot.");
Require(recovery.Get("recovery-smoke-001") is null, "Cleared recovery cache entry remained pending.");

var openCartService = new OpenCartService(db);
var openCartId = openCartService.Save(new[] { new CartLine { Variant = variant, Quantity = 1 } }, 50);
var reopenedCart = new OpenCartService(new PosDatabase()).Load(openCartId);
Require(reopenedCart is not null && reopenedCart.Value.Lines.Count == 1 && reopenedCart.Value.Lines[0].Quantity == 1 && reopenedCart.Value.Discount == 50,
    "Persisted open cart did not survive service/database reinitialization.");
openCartService.Delete(openCartId);
Require(!openCartService.ListOpen().Any(x => x.Id == openCartId), "Resumed open cart was not removed.");
Console.WriteLine("RECOVERY CACHE AND OPEN CART SMOKE PASSED: persisted draft, guarded clear, five-minute checkpoint setting and open-cart reload.");

// Exercise the legacy schema upgrade in an isolated database. Dropping provider columns
// from the active operations database would intentionally erase modern provider snapshots
// and invalidate the invoice/backup checks that follow.
var migrationPreviousDbPath = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
var migrationDbPath = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "legacy-payment-migration.db");
Environment.SetEnvironmentVariable("TIYA_DB_PATH", migrationDbPath);
var migrationDb = new PosDatabase();
migrationDb.Initialize();
var migrationAuth = new AuthService(migrationDb);
migrationAuth.CreateInitialManager("migration-admin", "مدیر مهاجرت", "migration-password-123");
var migrationManager = migrationAuth.Authenticate("migration-admin", "migration-password-123").Session!;
var migrationInventory = new InventoryService(migrationDb);
var migrationRow = migrationInventory.Search("TIYA-DEMO-001").Single();
var migrationVariant = new ProductVariant(migrationRow.VariantId, migrationRow.ProductId, migrationRow.ProductName,
    migrationRow.Barcode, migrationRow.Size, migrationRow.Color, migrationRow.SalePrice, migrationRow.Stock);
var migrationShift = new ShiftService(migrationDb).OpenShift(migrationManager, 0, "شیفت مهاجرت");
new SalesService(migrationDb).CommitSale(
    [new CartLine { Variant = migrationVariant }], 0,
    [new PaymentAllocation("نقدی", migrationVariant.SalePriceToman)],
    "legacy-payment-migration-sale", null, migrationShift, migrationManager.Username);
var paymentRowsBeforeMigration = Scalar(migrationDb, "SELECT COUNT(*) FROM sale_payments");
using (var legacySchema = migrationDb.OpenConnection())
{
    using var cmd = legacySchema.CreateCommand();
    cmd.CommandText = "DROP INDEX IF EXISTS ix_sale_payments_provider; ALTER TABLE sale_payments DROP COLUMN provider_key; ALTER TABLE sale_payments DROP COLUMN provider_name;";
    cmd.ExecuteNonQuery();
}
migrationDb.Initialize();
var migratedPaymentColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
using (var schema = migrationDb.OpenConnection())
{
    using var cmd = schema.CreateCommand();
    cmd.CommandText = "PRAGMA table_info(sale_payments)";
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) migratedPaymentColumns.Add(reader.GetString(1));
}
Require(migratedPaymentColumns.Contains("provider_key") && migratedPaymentColumns.Contains("provider_name"), "Legacy sale_payments schema was not upgraded.");
Require(Scalar(migrationDb, "SELECT COUNT(*) FROM sale_payments") == paymentRowsBeforeMigration, "Payment migration lost historical payment rows.");
Environment.SetEnvironmentVariable("TIYA_DB_PATH", migrationPreviousDbPath);

var settingsBeforeLegacyRead = settingsService.Load();
var legacySettingsJson = System.Text.Json.JsonSerializer.Serialize(new
{
    settingsBeforeLegacyRead.StoreName, settingsBeforeLegacyRead.ReceiptTitle, settingsBeforeLegacyRead.CurrencyDisplay,
    settingsBeforeLegacyRead.LowStockThreshold, settingsBeforeLegacyRead.CashEnabled, settingsBeforeLegacyRead.CardEnabled,
    settingsBeforeLegacyRead.DebtEnabled, settingsBeforeLegacyRead.SchemaVersion, settingsBeforeLegacyRead.Revision
});
using (var legacySettings = db.OpenConnection())
{
    using var cmd = legacySettings.CreateCommand();
    cmd.CommandText = "UPDATE store_settings SET settings_json=$json WHERE settings_key='store'";
    cmd.Parameters.AddWithValue("$json", legacySettingsJson);
    cmd.ExecuteNonQuery();
}
Require(settingsService.Load().CreditPaymentMethods.Count == 0, "Legacy settings without credit providers did not load with safe defaults.");
Require(settingsService.Load().InvoicePaperSize == "A4", "Legacy settings without paper size did not default safely to A4.");
Require(ScalarText(db, "PRAGMA integrity_check") == "ok", "SQLite integrity_check failed after schema migration.");

var previousDbPath = Environment.GetEnvironmentVariable("TIYA_DB_PATH");
try
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "concurrency.db"));
    var concurrentDb = new PosDatabase();
    concurrentDb.Initialize();
    var concurrentAuth = new AuthService(concurrentDb);
    concurrentAuth.CreateInitialManager("concurrency-admin", "مدیر آزمون هم‌زمانی", "concurrency-password-123");
    var concurrentManager = concurrentAuth.Authenticate("concurrency-admin", "concurrency-password-123").Session!;
    var concurrentInventory = new InventoryService(concurrentDb);
    var concurrentVariantId = concurrentInventory.AddProduct("کالای آزمون هم‌زمانی", "تست", "TIYA-CONC-001", "۶ سال", "قرمز", 1000, 500, 5, 0);
    var concurrentShiftId = new ShiftService(concurrentDb).OpenShift(concurrentManager, 0, "شیفت هم‌زمانی");
    var concurrentRow = concurrentInventory.Search("TIYA-CONC-001").Single();
    var concurrentVariant = new ProductVariant(concurrentRow.VariantId, concurrentRow.ProductId, concurrentRow.ProductName, concurrentRow.Barcode, concurrentRow.Size, concurrentRow.Color, concurrentRow.SalePrice, concurrentRow.Stock);
    var concurrentSales = new SalesService(concurrentDb);
    var concurrentLine = new CartLine { Variant = concurrentVariant, Quantity = 1 };
    var attempts = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        concurrentSales.CommitSale(new[] { concurrentLine }, 0, new[] { new PaymentAllocation("نقدی", 1000) },
            "concurrent-sale-idempotency-001", null, concurrentShiftId, concurrentManager.Username))).ToArray();
    var concurrentInvoices = await Task.WhenAll(attempts);
    Require(concurrentInvoices.Distinct(StringComparer.Ordinal).Count() == 1, "Concurrent identical sale requests returned different invoices.");
    using (var concurrentConnection = concurrentDb.OpenConnection())
    {
        using var countCommand = concurrentConnection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM sales";
        Require(Convert.ToInt64(countCommand.ExecuteScalar()) == 1, "Concurrent identical sale requests created duplicate sales.");
        countCommand.CommandText = "SELECT COUNT(*) FROM sale_payments";
        Require(Convert.ToInt64(countCommand.ExecuteScalar()) == 1, "Concurrent identical sale requests duplicated payment rows.");
        countCommand.CommandText = "PRAGMA integrity_check";
        Require(Convert.ToString(countCommand.ExecuteScalar()) == "ok", "SQLite integrity failed after concurrent sale requests.");
    }
    Require(concurrentInventory.Search("TIYA-CONC-001").Single().Stock == 4, "Concurrent identical sale requests decremented stock more than once.");
    Console.WriteLine("CONCURRENT SALE IDEMPOTENCY SMOKE PASSED: six simultaneous identical requests produced one invoice, one payment and one stock decrement.");
}
finally
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", previousDbPath);
}
var crashDbPath = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "crash-recovery.db");
Environment.SetEnvironmentVariable("TIYA_DB_PATH", crashDbPath);
var crashDb = new PosDatabase();
crashDb.Initialize();
var crashBaseline = Scalar(crashDb, "SELECT COUNT(*) FROM products");
var childStart = new System.Diagnostics.ProcessStartInfo
{
    FileName = "dotnet.exe",
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
    CreateNoWindow = true
};
childStart.ArgumentList.Add("run");
childStart.ArgumentList.Add("--project");
childStart.ArgumentList.Add(Path.Combine(args[0], "OperationsSmoke.csproj"));
childStart.ArgumentList.Add("--configuration");
childStart.ArgumentList.Add("Release");
childStart.ArgumentList.Add("--no-build");
childStart.ArgumentList.Add("--");
childStart.ArgumentList.Add("crash-child");
childStart.ArgumentList.Add(crashDbPath);
using (var child = System.Diagnostics.Process.Start(childStart) ?? throw new Exception("Could not start crash-recovery child process."))
{
    var ready = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
    Require(ready == "CRASH_CHILD_READY", "Crash-recovery child did not reach its uncommitted transaction state. Output: " + ready);
    child.Kill(entireProcessTree: true);
    Require(child.WaitForExit(10000), "Crash-recovery child did not terminate after forced process kill.");
}
Environment.SetEnvironmentVariable("TIYA_DB_PATH", crashDbPath);
var recoveredDb = new PosDatabase();
Require(Scalar(recoveredDb, "SELECT COUNT(*) FROM products") == crashBaseline, "Uncommitted product row survived abrupt process termination.");
Require(Scalar(recoveredDb, "SELECT COUNT(*) FROM products WHERE name='uncommitted-crash-row'") == 0, "Partial transaction was committed during crash recovery.");
Require(ScalarText(recoveredDb, "PRAGMA integrity_check") == "ok", "SQLite integrity_check failed after abrupt process termination.");
var crashRecoverySnapshot = new RecoveryCacheService(recoveredDb).Get("crash-recovery-cart");
Require(crashRecoverySnapshot is not null && crashRecoverySnapshot.OperationType == "sales-cart",
    "Persisted sales recovery cache did not survive abrupt process termination.");
using (var crashPayload = System.Text.Json.JsonDocument.Parse(crashRecoverySnapshot!.PayloadJson))
{
    Require(crashPayload.RootElement.GetProperty("DiscountToman").GetInt64() == 0,
        "Persisted recovery payload was corrupted after abrupt process termination.");
}
Console.WriteLine("PROCESS CRASH RECOVERY SMOKE PASSED: killed child during an open SQLite transaction; uncommitted write rolled back, recovery cache survived restart and database integrity remained ok.");


var backupService = new BackupService(db);
var backupPath = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "backup-roundtrip.db");
var emptyBackupPath = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "backup-empty-invalid.db");
if (File.Exists(backupPath)) File.Delete(backupPath);
if (File.Exists(backupPath + ".json")) File.Delete(backupPath + ".json");
var originalProductName = ScalarText(db, "SELECT p.name FROM products p JOIN variants v ON v.product_id=p.id WHERE v.barcode='TIYA-OPS-001'");
Require(!string.IsNullOrWhiteSpace(originalProductName), "Backup test source product was not found.");
var providerSnapshotBeforeBackup = ScalarText(db, "SELECT group_concat(COALESCE(provider_key,'NULL') || '/' || COALESCE(provider_name,'NULL') || '/' || amount_toman, ';') FROM (SELECT provider_key,provider_name,amount_toman FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + providerInvoice.Replace("'", "''") + "') ORDER BY id)");
Require(!string.IsNullOrWhiteSpace(providerSnapshotBeforeBackup), "Provider payment snapshot is missing before backup.");
var createdBackup = backupService.CreateBackup(backupPath, manager);
Require(File.Exists(createdBackup) && new FileInfo(createdBackup).Length > 0, "Backup file was not created.");
Require(File.Exists(backupPath + ".json"), "Backup manifest was not created.");
using (var backupCheck = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = backupPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
{
    backupCheck.Open();
    using var check = backupCheck.CreateCommand();
    check.CommandText = "PRAGMA integrity_check";
    Require(Convert.ToString(check.ExecuteScalar()) == "ok", "Created backup failed SQLite integrity_check.");
    check.CommandText = "SELECT COUNT(*) FROM sales";
    Require(Convert.ToInt64(check.ExecuteScalar()) == Scalar(db, "SELECT COUNT(*) FROM sales"), "Backup did not preserve the sales ledger.");
    check.CommandText = "SELECT group_concat(COALESCE(provider_key,'NULL') || '/' || COALESCE(provider_name,'NULL') || '/' || amount_toman, ';') FROM (SELECT provider_key,provider_name,amount_toman FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number=$invoice) ORDER BY id)";
    check.Parameters.AddWithValue("$invoice", providerInvoice);
    Require(Convert.ToString(check.ExecuteScalar()) == providerSnapshotBeforeBackup, "Backup file did not preserve dynamic credit provider identity/name snapshots.");
}
using (var mutate = db.OpenConnection())
{
    using var command = mutate.CreateCommand();
    command.CommandText = "UPDATE products SET name='نام تغییر یافته پس از پشتیبان' WHERE id=(SELECT product_id FROM variants WHERE barcode='TIYA-OPS-001')";
    Require(command.ExecuteNonQuery() == 1, "Could not mutate the source database for restore verification.");
}
Require(ScalarText(db, "SELECT p.name FROM products p JOIN variants v ON v.product_id=p.id WHERE v.barcode='TIYA-OPS-001'") == "نام تغییر یافته پس از پشتیبان",
    "Backup restore test mutation was not applied.");
backupService.Restore(backupPath, manager);
Require(ScalarText(db, "SELECT p.name FROM products p JOIN variants v ON v.product_id=p.id WHERE v.barcode='TIYA-OPS-001'") == originalProductName,
    "Restore did not reinstate the pre-mutation product data.");
Require(ScalarText(db, "PRAGMA integrity_check") == "ok", "Restored live database failed integrity_check.");
Require(ScalarText(db, "SELECT group_concat(COALESCE(provider_key,'NULL') || '/' || COALESCE(provider_name,'NULL') || '/' || amount_toman, ';') FROM (SELECT provider_key,provider_name,amount_toman FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + providerInvoice.Replace("'", "''") + "') ORDER BY id)") == providerSnapshotBeforeBackup,
    "Restore changed dynamic credit provider identity/name snapshots.");
Require(Scalar(db, "SELECT COUNT(*) FROM audit_log WHERE action='backup.restore'") >= 1, "Restore audit event was not recorded.");
Require(Directory.GetFiles(backupService.DefaultBackupDirectory, "TIYA_BEFORE_RESTORE_*.db").Length >= 1,
    "Emergency pre-restore snapshot was not created.");
using (var empty = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = emptyBackupPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
{
    empty.Open();
    using var command = empty.CreateCommand();
    command.CommandText = "CREATE TABLE unrelated(id INTEGER PRIMARY KEY)";
    command.ExecuteNonQuery();
}
Expect<InvalidDataException>(() => backupService.Restore(emptyBackupPath, manager),
    "Restore accepted an unrelated but structurally valid SQLite database.");
Require(ScalarText(db, "SELECT p.name FROM products p JOIN variants v ON v.product_id=p.id WHERE v.barcode='TIYA-OPS-001'") == originalProductName,
    "Rejected invalid restore changed the live database.");
Require(ScalarText(db, "PRAGMA integrity_check") == "ok", "Live database integrity failed after rejected restore.");

var invoicePdf = new InvoicePdfService(db);
var mixedInvoiceDocument = invoicePdf.LoadInvoice(mixedInvoice);
Require(mixedInvoiceDocument.InvoiceNumber == mixedInvoice && mixedInvoiceDocument.Lines.Count == 1 && mixedInvoiceDocument.PaperSize == "A4",
    "Invoice document did not load the saved invoice and its line items.");
Require(mixedInvoiceDocument.CustomerName == "مشتری آزمون" && mixedInvoiceDocument.CustomerMobile == "09120000002",
    "Invoice PDF customer snapshot was not loaded correctly.");
Require(mixedInvoiceDocument.TotalToman == 1900 && mixedInvoiceDocument.DiscountToman == 100,
    "Invoice PDF totals are incorrect.");
var providerInvoiceDocument = invoicePdf.LoadInvoice(providerInvoice);
Require(providerInvoiceDocument.Payments.Any(x => x.Method == "دیجی‌پی" && x.AmountToman == 600) &&
        providerInvoiceDocument.Payments.Any(x => x.Method == "اسنپ‌پی" && x.AmountToman == 400),
    "Dynamic credit provider names or payment amounts were lost from the invoice. Actual payments: " + string.Join("; ", providerInvoiceDocument.Payments.Select(x => x.Method + "=" + x.AmountToman)) + "; raw rows: " + ScalarText(db, "SELECT group_concat(COALESCE(provider_name,'NULL') || '=' || amount_toman, ';') FROM sale_payments WHERE sale_id=(SELECT id FROM sales WHERE invoice_number='" + providerInvoice.Replace("'", "''") + "')"));
var pdfPath = Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "invoice-acceptance.pdf");
var generatedPdf = invoicePdf.GeneratePdf(mixedInvoice, pdfPath);
Require(File.Exists(generatedPdf) && new FileInfo(generatedPdf).Length > 1000,
    "Invoice PDF file was not generated or is unexpectedly small.");
var pdfBytes = File.ReadAllBytes(generatedPdf);
Require(System.Text.Encoding.ASCII.GetString(pdfBytes, 0, Math.Min(8, pdfBytes.Length)).StartsWith("%PDF-"),
    "Invoice output does not have a PDF file signature.");
var pdfTail = System.Text.Encoding.ASCII.GetString(pdfBytes, Math.Max(0, pdfBytes.Length - 32), Math.Min(32, pdfBytes.Length));
Require(pdfTail.Contains("%%EOF"), "Invoice PDF is missing its EOF marker.");
Require(System.Text.Encoding.ASCII.GetString(pdfBytes).Contains("/Type /Page"),
    "Invoice PDF does not contain a page object.");
RequirePdfPageSize(generatedPdf, 595.28, 841.89, "A4 invoice");
var reprintedPdf = invoicePdf.GeneratePdf(mixedInvoice, Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "invoice-reprint.pdf"));
Require(File.Exists(reprintedPdf) && new FileInfo(reprintedPdf).Length > 1000,
    "Reprinting an existing invoice did not produce a PDF.");
RequirePdfPageSize(reprintedPdf, 595.28, 841.89, "A4 reprint");
var paperSizeBeforeA5 = settingsService.Load();
settingsService.Save(paperSizeBeforeA5 with { InvoicePaperSize = "A5" }, manager.Username, paperSizeBeforeA5.Revision);
var a5Document = invoicePdf.LoadInvoice(mixedInvoice);
Require(a5Document.PaperSize == "A5", "Invoice document did not use the configured A5 paper size.");
var a5Pdf = invoicePdf.GeneratePdf(mixedInvoice, Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "invoice-a5.pdf"));
Require(File.Exists(a5Pdf) && new FileInfo(a5Pdf).Length > 1000, "A5 invoice PDF was not generated.");
RequirePdfPageSize(a5Pdf, 419.53, 595.28, "A5 invoice");
var a5ReprintPdf = invoicePdf.GeneratePdf(mixedInvoice, Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "invoice-a5-reprint.pdf"));
RequirePdfPageSize(a5ReprintPdf, 419.53, 595.28, "A5 reprint");
var paperSizeAfterA5 = settingsService.Load();
settingsService.Save(paperSizeAfterA5 with { InvoicePaperSize = "A4" }, manager.Username, paperSizeAfterA5.Revision);
Require(invoicePdf.LoadInvoice(mixedInvoice).PaperSize == "A4", "A4 invoice paper setting did not restore after A5 test.");
var a4ReprintAfterRestore = invoicePdf.GeneratePdf(mixedInvoice, Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "invoice-a4-reprint-after-restore.pdf"));
RequirePdfPageSize(a4ReprintAfterRestore, 595.28, 841.89, "A4 reprint after restoring settings");
Expect<KeyNotFoundException>(() => invoicePdf.GeneratePdf("T000000000000000"),
    "PDF service generated an invoice for an unknown invoice number.");
Console.WriteLine("INVOICE PDF INTEGRATION PASSED: Persian RTL PDF file, invoice/customer/line/payment data, dynamic provider labels, totals, page structure and reprint.");

Console.WriteLine("BACKUP/RESTORE INTEGRATION PASSED: SQLite backup, manifest, content verification, restore round-trip, emergency snapshot, audit event and invalid-source rejection.");

Console.WriteLine("OPERATIONS SMOKE PASSED: purchase, supplier ledger, cash/card/provider-credit sales, customer debt/deposit, stock, shifts, reports, role boundaries, legacy migration, SQLite integrity, concurrent sale idempotency and process-crash transaction recovery.");
'@ | Set-Content (Join-Path $temp 'Program.cs')
    & dotnet.exe run --project (Join-Path $temp 'OperationsSmoke.csproj') --configuration Release -- $temp
    if ($LASTEXITCODE -ne 0) { throw 'Operations smoke test failed' }
} finally {
    $env:TIYA_DB_PATH = $old
    if (Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}
