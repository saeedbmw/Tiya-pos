using Microsoft.Data.Sqlite;
using TiyaPos.Services;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var root = Path.Combine(Path.GetTempPath(), "tiya-stage60-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("TIYA_DB_PATH", Path.Combine(root, "smoke.db"));
try
{
    var database = new PosDatabase();
    database.Initialize();
    database.Initialize(); // migrations and seeding must be safe to repeat

    using var connection = database.OpenConnection();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA integrity_check;";
    var integrity = Convert.ToString(command.ExecuteScalar());
    Require(integrity == "ok", "SQLite integrity_check did not return 'ok'.");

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
    Console.WriteLine("SCOPE | database initialization/schema smoke test; no WPF UI or end-to-end sale.");
}
finally
{
    Environment.SetEnvironmentVariable("TIYA_DB_PATH", null);
    try { Directory.Delete(root, recursive: true); } catch { /* Windows may briefly retain SQLite handles. */ }
}
