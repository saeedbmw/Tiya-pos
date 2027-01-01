using Microsoft.Data.Sqlite;
using System.IO;

namespace TiyaPos.Services;

public sealed class PosDatabase
{
    private readonly string _connectionString;
    public string DatabasePath { get; }
    public PosDatabase(string? databasePath = null)
    {
        var configuredPath = string.IsNullOrWhiteSpace(databasePath)
            ? Environment.GetEnvironmentVariable("TIYA_DB_PATH")
            : databasePath;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            DatabasePath = Path.GetFullPath(configuredPath.Trim());
            var configuredFolder = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrWhiteSpace(configuredFolder)) Directory.CreateDirectory(configuredFolder);
        }
        else
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIYA", "POS");
            Directory.CreateDirectory(folder);
            DatabasePath = Path.Combine(folder, "tiya-pos.db");
        }
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, ForeignKeys = true, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Initialize()
    {
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS products (
          id INTEGER PRIMARY KEY, name TEXT NOT NULL, category TEXT, image_path TEXT,
          is_active INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS variants (
          id INTEGER PRIMARY KEY, product_id INTEGER NOT NULL REFERENCES products(id),
          barcode TEXT NOT NULL UNIQUE, size TEXT, color TEXT, sale_price_toman INTEGER NOT NULL CHECK(sale_price_toman >= 0),
          purchase_price_toman INTEGER, stock_quantity INTEGER NOT NULL DEFAULT 0 CHECK(stock_quantity >= 0),
          min_stock_quantity INTEGER NOT NULL DEFAULT 0 CHECK(min_stock_quantity >= 0), defective_quantity INTEGER NOT NULL DEFAULT 0 CHECK(defective_quantity >= 0), is_active INTEGER NOT NULL DEFAULT 1
        );
        CREATE INDEX IF NOT EXISTS ix_variants_barcode ON variants(barcode);
        CREATE TABLE IF NOT EXISTS suppliers (
          id INTEGER PRIMARY KEY, name TEXT NOT NULL, mobile TEXT, note TEXT,
          is_active INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS purchase_receipts (
          id INTEGER PRIMARY KEY, operation_key TEXT NOT NULL UNIQUE,
          supplier_id INTEGER REFERENCES suppliers(id), invoice_number TEXT,
          total_toman INTEGER NOT NULL CHECK(total_toman >= 0), note TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE TABLE IF NOT EXISTS purchase_receipt_lines (
          id INTEGER PRIMARY KEY, receipt_id INTEGER NOT NULL REFERENCES purchase_receipts(id),
          variant_id INTEGER NOT NULL REFERENCES variants(id), quantity INTEGER NOT NULL CHECK(quantity > 0),
          unit_cost_toman INTEGER NOT NULL CHECK(unit_cost_toman >= 0), line_total_toman INTEGER NOT NULL CHECK(line_total_toman >= 0)
        );
        CREATE INDEX IF NOT EXISTS ix_purchase_receipts_date ON purchase_receipts(created_at DESC);
        CREATE TABLE IF NOT EXISTS supplier_ledger (
          id INTEGER PRIMARY KEY, supplier_id INTEGER NOT NULL REFERENCES suppliers(id),
          receipt_id INTEGER REFERENCES purchase_receipts(id), payment_id INTEGER,
          entry_type TEXT NOT NULL CHECK(entry_type IN ('purchase','payment')),
          amount_toman INTEGER NOT NULL CHECK(amount_toman > 0), note TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE INDEX IF NOT EXISTS ix_supplier_ledger_supplier ON supplier_ledger(supplier_id,created_at DESC);
        CREATE TABLE IF NOT EXISTS supplier_payments (
          id INTEGER PRIMARY KEY, supplier_id INTEGER NOT NULL REFERENCES suppliers(id),
          amount_toman INTEGER NOT NULL CHECK(amount_toman > 0), method TEXT NOT NULL CHECK(method IN ('نقدی','کارت‌به‌کارت','چک')),
          reference TEXT, check_due_date TEXT, check_image_path TEXT,
          status TEXT NOT NULL DEFAULT 'ثبت_شده' CHECK(status IN ('ثبت_شده','صادر_شده','وصول_شده','برگشتی')),
          note TEXT, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator',
          operation_key TEXT
        );
        CREATE TABLE IF NOT EXISTS supplier_payment_batches (
          operation_key TEXT PRIMARY KEY, supplier_id INTEGER NOT NULL REFERENCES suppliers(id),
          total_amount_toman INTEGER NOT NULL CHECK(total_amount_toman > 0),
          cash_amount_toman INTEGER NOT NULL CHECK(cash_amount_toman >= 0),
          check_amount_toman INTEGER NOT NULL CHECK(check_amount_toman >= 0),
          check_reference TEXT, check_due_date TEXT, check_image_path TEXT, note TEXT,
          cash_payment_id INTEGER, check_payment_id INTEGER,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
          CHECK(cash_amount_toman + check_amount_toman = total_amount_toman)
        );
        CREATE TABLE IF NOT EXISTS stocktake_sessions (
          id INTEGER PRIMARY KEY, operation_key TEXT NOT NULL UNIQUE, note TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE TABLE IF NOT EXISTS stocktake_lines (
          id INTEGER PRIMARY KEY, session_id INTEGER NOT NULL REFERENCES stocktake_sessions(id),
          variant_id INTEGER NOT NULL REFERENCES variants(id), system_quantity INTEGER NOT NULL,
          counted_quantity INTEGER NOT NULL CHECK(counted_quantity >= 0), difference INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS defective_movements (
          id INTEGER PRIMARY KEY, variant_id INTEGER NOT NULL REFERENCES variants(id),
          quantity INTEGER NOT NULL CHECK(quantity > 0), movement_type TEXT NOT NULL CHECK(movement_type IN ('to_defective','to_sellable','disposed')),
          note TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE TABLE IF NOT EXISTS expense_categories (
          id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, is_active INTEGER NOT NULL DEFAULT 1
        );
        CREATE TABLE IF NOT EXISTS expenses (
          id INTEGER PRIMARY KEY, category TEXT NOT NULL, amount_toman INTEGER NOT NULL CHECK(amount_toman > 0),
          payment_method TEXT NOT NULL CHECK(payment_method IN ('نقدی','کارتخوان','کارت‌به‌کارت','چک')),
          description TEXT, created_by TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_expenses_created ON expenses(created_at DESC);
        INSERT OR IGNORE INTO expense_categories(name) VALUES ('اجاره'),('حقوق'),('آب و برق و گاز'),('اینترنت'),('بسته‌بندی'),('ارسال'),('تبلیغات'),('سایر');
        CREATE INDEX IF NOT EXISTS ix_products_name ON products(name);
        CREATE TABLE IF NOT EXISTS sales (
          id INTEGER PRIMARY KEY, operation_key TEXT NOT NULL UNIQUE, invoice_number TEXT NOT NULL UNIQUE,
          subtotal_toman INTEGER NOT NULL, discount_toman INTEGER NOT NULL, total_toman INTEGER NOT NULL,
          payment_method TEXT NOT NULL, received_toman INTEGER NOT NULL DEFAULT 0,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator', shift_id INTEGER REFERENCES shift_sessions(id)
        );
        CREATE TABLE IF NOT EXISTS invoice_number_sequence (
          id INTEGER PRIMARY KEY CHECK(id=1), next_number INTEGER NOT NULL CHECK(next_number BETWEEN 1 AND 1000000)
        );
        INSERT OR IGNORE INTO invoice_number_sequence(id,next_number) VALUES(1,1);
        CREATE TABLE IF NOT EXISTS invoice_number_reservations (
          operation_key TEXT PRIMARY KEY, invoice_number TEXT NOT NULL UNIQUE CHECK(length(invoice_number)=6)
        );
        UPDATE invoice_number_sequence SET next_number=MAX(
          next_number,
          COALESCE((SELECT MAX(CAST(invoice_number AS INTEGER))+1 FROM sales WHERE length(invoice_number)=6 AND invoice_number NOT GLOB '*[^0-9]*'),1),
          COALESCE((SELECT MAX(CAST(invoice_number AS INTEGER))+1 FROM invoice_number_reservations WHERE length(invoice_number)=6 AND invoice_number NOT GLOB '*[^0-9]*'),1)
        ) WHERE id=1;        CREATE TABLE IF NOT EXISTS sale_lines (
          id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL REFERENCES sales(id), variant_id INTEGER NOT NULL REFERENCES variants(id),
          product_name_snapshot TEXT NOT NULL, barcode_snapshot TEXT NOT NULL, size_snapshot TEXT, color_snapshot TEXT,
          quantity INTEGER NOT NULL CHECK(quantity > 0), unit_price_toman INTEGER NOT NULL, line_total_toman INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS stock_movements (
          id INTEGER PRIMARY KEY, variant_id INTEGER NOT NULL REFERENCES variants(id), movement_type TEXT NOT NULL,
          quantity_delta INTEGER NOT NULL, reference_type TEXT, reference_id INTEGER, note TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE TABLE IF NOT EXISTS stock_adjustments (
          operation_key TEXT PRIMARY KEY, variant_id INTEGER NOT NULL REFERENCES variants(id),
          quantity_delta INTEGER NOT NULL CHECK(quantity_delta <> 0), reason TEXT NOT NULL, reason_category TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, created_by TEXT NOT NULL DEFAULT 'local-operator'
        );
        CREATE TABLE IF NOT EXISTS app_users (
          id INTEGER PRIMARY KEY, username TEXT NOT NULL UNIQUE, display_name TEXT NOT NULL,
          password_hash TEXT NOT NULL DEFAULT '', role TEXT NOT NULL CHECK(role IN ('manager','seller')),
          is_active INTEGER NOT NULL DEFAULT 1, failed_attempts INTEGER NOT NULL DEFAULT 0, lock_until TEXT, password_changed_at TEXT, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS audit_log (
          id INTEGER PRIMARY KEY, actor TEXT NOT NULL, action TEXT NOT NULL, entity_type TEXT NOT NULL,
          entity_id TEXT, details_json TEXT, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS store_settings (
          settings_key TEXT PRIMARY KEY, settings_json TEXT NOT NULL,
          revision INTEGER NOT NULL CHECK(revision > 0), updated_by TEXT NOT NULL,
          updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS payment_methods (
          method_id TEXT PRIMARY KEY, title TEXT NOT NULL COLLATE NOCASE UNIQUE,
          method_group TEXT NOT NULL CHECK(method_group IN ('cash','card','store_credit','provider_credit')),
          is_active INTEGER NOT NULL DEFAULT 1 CHECK(is_active IN (0,1)),
          sort_order INTEGER NOT NULL DEFAULT 0, is_system INTEGER NOT NULL DEFAULT 0 CHECK(is_system IN (0,1)),
          config_json TEXT NOT NULL DEFAULT '{}', created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
          updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_payment_methods_active_order ON payment_methods(is_active,sort_order);
        CREATE TABLE IF NOT EXISTS shift_sessions (
          id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES app_users(id),
          opened_by TEXT NOT NULL, opening_cash_toman INTEGER NOT NULL CHECK(opening_cash_toman >= 0),
          opened_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, closed_by TEXT,
          closed_at TEXT, actual_cash_toman INTEGER CHECK(actual_cash_toman IS NULL OR actual_cash_toman >= 0),
          expected_cash_toman INTEGER, cash_difference_toman INTEGER, status TEXT NOT NULL DEFAULT 'open' CHECK(status IN ('open','closed')),
          note TEXT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_shift_one_open_per_user ON shift_sessions(user_id) WHERE status='open';
        CREATE INDEX IF NOT EXISTS ix_shift_sessions_opened ON shift_sessions(opened_at DESC);
        CREATE TABLE IF NOT EXISTS shift_cash_movements (
          id INTEGER PRIMARY KEY, shift_id INTEGER NOT NULL REFERENCES shift_sessions(id),
          movement_type TEXT NOT NULL CHECK(movement_type IN ('cash_in','cash_out')),
          amount_toman INTEGER NOT NULL CHECK(amount_toman > 0), reason TEXT NOT NULL,
          created_by TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS open_carts (
          id TEXT PRIMARY KEY, label TEXT NOT NULL, cart_json TEXT NOT NULL,
          discount_toman INTEGER NOT NULL DEFAULT 0 CHECK(discount_toman >= 0),
          updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_open_carts_updated ON open_carts(updated_at DESC);
        CREATE TABLE IF NOT EXISTS recovery_cache (
          cache_key TEXT PRIMARY KEY, operation_type TEXT NOT NULL, payload_json TEXT NOT NULL,
          updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_recovery_cache_updated ON recovery_cache(updated_at DESC);
        CREATE TABLE IF NOT EXISTS sale_payments (
          id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL REFERENCES sales(id) ON DELETE RESTRICT,
          method_id TEXT, method TEXT NOT NULL,
          amount_toman INTEGER NOT NULL CHECK(amount_toman >= 0),
          status TEXT NOT NULL DEFAULT 'ثبت_دستی',
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_sale_payments_sale ON sale_payments(sale_id);
        CREATE TABLE IF NOT EXISTS customers (
          id INTEGER PRIMARY KEY, mobile TEXT NOT NULL UNIQUE, full_name TEXT NOT NULL,
          birth_date TEXT, note TEXT, deposit_balance_toman INTEGER NOT NULL DEFAULT 0,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, is_active INTEGER NOT NULL DEFAULT 1
        );
        CREATE TABLE IF NOT EXISTS customer_ledger (
          id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id),
          sale_id INTEGER REFERENCES sales(id), entry_type TEXT NOT NULL,
          amount_toman INTEGER NOT NULL CHECK(amount_toman > 0), note TEXT,
          created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE TABLE IF NOT EXISTS customer_operations (
          operation_key TEXT PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id),
          operation_type TEXT NOT NULL CHECK(operation_type IN ('payment','deposit','deposit_apply')),
          amount_toman INTEGER NOT NULL CHECK(amount_toman > 0), method TEXT NOT NULL,
          note TEXT NOT NULL, actor TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        );
        CREATE INDEX IF NOT EXISTS ix_customer_ledger_customer ON customer_ledger(customer_id, created_at DESC);
        """;
        cmd.ExecuteNonQuery();
        // Add structured adjustment reason category to databases created by earlier builds.
        using (var adjustmentColumns = db.CreateCommand())
        {
            adjustmentColumns.CommandText = "PRAGMA table_info(stock_adjustments)";
            using var reader = adjustmentColumns.ExecuteReader();
            var hasReasonCategory = false;
            while (reader.Read()) if (reader.GetString(1) == "reason_category") hasReasonCategory = true;
            reader.Close();
            if (!hasReasonCategory)
            {
                using var alter = db.CreateCommand();
                alter.CommandText = "ALTER TABLE stock_adjustments ADD COLUMN reason_category TEXT";
                alter.ExecuteNonQuery();
            }
        }
        // Keep cardex reads efficient on long-running local databases.
        using (var stockMovementIndexes = db.CreateCommand())
        {
            stockMovementIndexes.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_stock_movements_variant_created
                    ON stock_movements(variant_id,created_at DESC,id DESC);
                CREATE INDEX IF NOT EXISTS ix_stock_movements_created
                    ON stock_movements(created_at DESC,id DESC);
                """;
            stockMovementIndexes.ExecuteNonQuery();
        }
        // Preserve the customer attached to suspended carts on databases created by earlier builds.
        // Preserve invoice reservations on suspended carts created by earlier builds.
        using (var openCartInvoiceColumns = db.CreateCommand())
        {
            openCartInvoiceColumns.CommandText = "PRAGMA table_info(open_carts)";
            using var reader = openCartInvoiceColumns.ExecuteReader();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) names.Add(reader.GetString(1));
            reader.Close();
            if (!names.Contains("invoice_number")) { using var alter = db.CreateCommand(); alter.CommandText = "ALTER TABLE open_carts ADD COLUMN invoice_number TEXT"; alter.ExecuteNonQuery(); }
            if (!names.Contains("operation_key")) { using var alter = db.CreateCommand(); alter.CommandText = "ALTER TABLE open_carts ADD COLUMN operation_key TEXT"; alter.ExecuteNonQuery(); }
        }        using (var openCartColumns = db.CreateCommand())
        {
            openCartColumns.CommandText = "PRAGMA table_info(open_carts)";
            using var reader = openCartColumns.ExecuteReader();
            var hasCustomerId = false;
            while (reader.Read()) if (reader.GetString(1) == "customer_id") hasCustomerId = true;
            reader.Close();
            if (!hasCustomerId)
            {
                using var alter = db.CreateCommand();
                alter.CommandText = "ALTER TABLE open_carts ADD COLUMN customer_id INTEGER REFERENCES customers(id)";
                alter.ExecuteNonQuery();
            }
        }
        using (var salesColumns = db.CreateCommand())
        {
            salesColumns.CommandText = "PRAGMA table_info(sales)";
            using var reader = salesColumns.ExecuteReader(); var hasShiftId = false;
            while (reader.Read()) if (reader.GetString(1) == "shift_id") hasShiftId = true;
            reader.Close();
            if (!hasShiftId) { using var alter = db.CreateCommand(); alter.CommandText = "ALTER TABLE sales ADD COLUMN shift_id INTEGER REFERENCES shift_sessions(id)"; alter.ExecuteNonQuery(); }
        }
        // Forward-compatible migration for databases created by earlier alpha builds.
        using (var columns = db.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(sales)";
            using var reader = columns.ExecuteReader();
            var hasCustomerId = false;
            while (reader.Read()) if (reader.GetString(1) == "customer_id") hasCustomerId = true;
            reader.Close();
            if (!hasCustomerId)
            {
                using var alter = db.CreateCommand();
                alter.CommandText = "ALTER TABLE sales ADD COLUMN customer_id INTEGER REFERENCES customers(id)";
                alter.ExecuteNonQuery();
            }
        }
        // Safe forward migration for existing databases.
        using (var variantColumns = db.CreateCommand())
        {
            variantColumns.CommandText = "PRAGMA table_info(variants)";
            using var reader = variantColumns.ExecuteReader(); var hasMinimum = false;
            while (reader.Read()) if (reader.GetString(1) == "min_stock_quantity") hasMinimum = true;
            reader.Close();
            if (!hasMinimum) { using var alter = db.CreateCommand(); alter.CommandText = "ALTER TABLE variants ADD COLUMN min_stock_quantity INTEGER NOT NULL DEFAULT 0 CHECK(min_stock_quantity >= 0)"; alter.ExecuteNonQuery(); }
        }
        using (var defectiveColumns = db.CreateCommand())
        {
            defectiveColumns.CommandText = "PRAGMA table_info(variants)";
            using var reader = defectiveColumns.ExecuteReader(); var hasDefective = false;
            while (reader.Read()) if (reader.GetString(1) == "defective_quantity") hasDefective = true;
            reader.Close();
            if (!hasDefective) { using var alter = db.CreateCommand(); alter.CommandText = "ALTER TABLE variants ADD COLUMN defective_quantity INTEGER NOT NULL DEFAULT 0 CHECK(defective_quantity >= 0)"; alter.ExecuteNonQuery(); }
        }
        // Authentication hardening migrations for databases created by earlier builds.
        using (var userColumns = db.CreateCommand())
        {
            userColumns.CommandText = "PRAGMA table_info(app_users)";
            using var reader = userColumns.ExecuteReader();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) names.Add(reader.GetString(1));
            reader.Close();
            foreach (var migration in new (string Name, string Sql)[]
            {
                ("failed_attempts", "ALTER TABLE app_users ADD COLUMN failed_attempts INTEGER NOT NULL DEFAULT 0"),
                ("lock_until", "ALTER TABLE app_users ADD COLUMN lock_until TEXT"),
                ("password_changed_at", "ALTER TABLE app_users ADD COLUMN password_changed_at TEXT")
            })
            {
                if (!names.Contains(migration.Name)) { using var alter = db.CreateCommand(); alter.CommandText = migration.Sql; alter.ExecuteNonQuery(); }
            }
        }
        MigratePaymentSchemas(db);
        MigrateSaleCancellationColumns(db);
        MigrateSupplierPaymentOperationKey(db);
        MigrateRemovedReturnSchema(db);
        SeedPaymentMethods(db);
        SeedDemoData(db);
    }



    private static void MigrateSaleCancellationColumns(SqliteConnection db)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var columns = db.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(sales)";
            using var reader = columns.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(1));
        }

        foreach (var migration in new (string Name, string Sql)[]
        {
            ("cancelled_at", "ALTER TABLE sales ADD COLUMN cancelled_at TEXT"),
            ("cancelled_by", "ALTER TABLE sales ADD COLUMN cancelled_by TEXT"),
            ("cancellation_reason", "ALTER TABLE sales ADD COLUMN cancellation_reason TEXT")
        })
        {
            if (names.Contains(migration.Name)) continue;
            using var alter = db.CreateCommand();
            alter.CommandText = migration.Sql;
            alter.ExecuteNonQuery();
        }

        using var index = db.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS ix_sales_active_created ON sales(cancelled_at,created_at DESC)";
        index.ExecuteNonQuery();
    }

    private static void MigrateSupplierPaymentOperationKey(SqliteConnection db)
    {
        using(var columns=db.CreateCommand())
        {
            columns.CommandText="PRAGMA table_info(supplier_payments)";
            using var reader=columns.ExecuteReader(); var hasOperationKey=false;
            while(reader.Read()) if(reader.GetString(1)=="operation_key") hasOperationKey=true;
            reader.Close();
            if(!hasOperationKey)
            {
                using var alter=db.CreateCommand();
                alter.CommandText="ALTER TABLE supplier_payments ADD COLUMN operation_key TEXT";
                alter.ExecuteNonQuery();
            }
        }
        using var index=db.CreateCommand();
        index.CommandText="CREATE UNIQUE INDEX IF NOT EXISTS ux_supplier_payments_operation_key ON supplier_payments(operation_key) WHERE operation_key IS NOT NULL";
        index.ExecuteNonQuery();
    }

    private static bool HasColumn(SqliteConnection db, SqliteTransaction tx, string table, string column)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void MigratePaymentSchemas(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        var hasMethodId = HasColumn(db, tx, "sale_payments", "method_id");
        var hasReference = HasColumn(db, tx, "sale_payments", "reference");
        if (!hasMethodId || hasReference)
        {
            using var migrate = db.CreateCommand(); migrate.Transaction = tx;
            var methodIdExpression = hasMethodId
                ? "method_id"
                : "CASE method WHEN 'نقدی' THEN 'cash' WHEN 'کارتخوان' THEN 'card' WHEN 'نسیه' THEN 'store_credit' ELSE NULL END";
            migrate.CommandText = $"""
                CREATE TABLE sale_payments_v3 (
                  id INTEGER PRIMARY KEY, sale_id INTEGER NOT NULL REFERENCES sales(id) ON DELETE RESTRICT,
                  method_id TEXT, method TEXT NOT NULL,
                  amount_toman INTEGER NOT NULL CHECK(amount_toman >= 0),
                  status TEXT NOT NULL DEFAULT 'ثبت_دستی',
                  created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                INSERT INTO sale_payments_v3(id,sale_id,method_id,method,amount_toman,status,created_at)
                SELECT id,sale_id,{methodIdExpression},method,amount_toman,status,created_at
                FROM sale_payments;
                DROP TABLE sale_payments;
                ALTER TABLE sale_payments_v3 RENAME TO sale_payments;
                CREATE INDEX IF NOT EXISTS ix_sale_payments_sale ON sale_payments(sale_id);
                """;
            migrate.ExecuteNonQuery();
        }
        tx.Commit();
    }



    private static readonly string[] RemovedReturnTables =
    [
        "sales_returns", "sales_return_lines", "sales_exchange_lines", "return_settlements"
    ];

    private static string QuoteSqliteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private void MigrateRemovedReturnSchema(SqliteConnection db)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var list = db.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using var reader = list.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(0);
                if (RemovedReturnTables.Contains(name, StringComparer.OrdinalIgnoreCase)) existing.Add(name);
            }
        }
        if (existing.Count == 0) return;

        var allTables = new List<string>();
        using (var list = db.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
            using var reader = list.ExecuteReader();
            while (reader.Read()) allTables.Add(reader.GetString(0));
        }

        var references = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in allTables)
        {
            using var foreignKeys = db.CreateCommand();
            foreignKeys.CommandText = "PRAGMA foreign_key_list(" + QuoteSqliteIdentifier(table) + ")";
            using var reader = foreignKeys.ExecuteReader();
            while (reader.Read())
            {
                var referencedTable = reader.GetString(2);
                if (!existing.Contains(referencedTable)) continue;
                if (!existing.Contains(table))
                    throw new InvalidOperationException("حذف امن جداول مرجوعی متوقف شد؛ جدول " + table + " هنوز به " + referencedTable + " وابستگی خارجی دارد.");
                if (!references.TryGetValue(table, out var targets))
                    references[table] = targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                targets.Add(referencedTable);
            }
        }

        var remaining = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var dropOrder = new List<string>();
        while (remaining.Count > 0)
        {
            var leaf = remaining.FirstOrDefault(candidate =>
                !remaining.Any(other => !string.Equals(other, candidate, StringComparison.OrdinalIgnoreCase)
                    && references.TryGetValue(other, out var targets) && targets.Contains(candidate)));
            if (leaf is null)
                throw new InvalidOperationException("وابستگی میان جداول مرجوعی چرخه‌ای است؛ مهاجرت مخرب انجام نشد.");
            dropOrder.Add(leaf);
            remaining.Remove(leaf);
        }

        var backupDirectory = Path.Combine(Path.GetDirectoryName(DatabasePath)!, "Backups");
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, "TIYA_PRE_REMOVE_RETURNS_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N") + ".db");
        new BackupService(this).CreateMigrationBackup(backupPath);

        using var tx = db.BeginTransaction();
        foreach (var table in dropOrder)
        {
            using var drop = db.CreateCommand();
            drop.Transaction = tx;
            drop.CommandText = "DROP TABLE " + QuoteSqliteIdentifier(table);
            drop.ExecuteNonQuery();
        }
        using (var check = db.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA foreign_key_check";
            using var reader = check.ExecuteReader();
            if (reader.Read())
                throw new InvalidOperationException("پس از پاک‌سازی جداول مرجوعی، بررسی کلیدهای خارجی ناموفق بود؛ تراکنش لغو شد.");
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES('system','database.legacy_returns_removed','database','stage61',$details)";
            audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new
            {
                removedTables = dropOrder, backupPath, migration = "stage61.remove-legacy-returns.v1"
            }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void SeedPaymentMethods(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        foreach (var method in new (string Id, string Title, string Group, int Order)[]
        {
            ("cash", "نقدی", "cash", 10),
            ("card", "کارتخوان", "card", 20),
            ("card_transfer", "کارت‌به‌کارت", "card", 25),
            ("store_credit", "نسیه", "store_credit", 30)
        })
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO payment_methods(method_id,title,method_group,is_active,sort_order,is_system) VALUES($id,$title,$group,1,$order,1)";
            cmd.Parameters.AddWithValue("$id", method.Id); cmd.Parameters.AddWithValue("$title", method.Title);
            cmd.Parameters.AddWithValue("$group", method.Group); cmd.Parameters.AddWithValue("$order", method.Order);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void SeedDemoData(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM products";
        if ((long)(check.ExecuteScalar() ?? 0L) > 0) return;
        using var tx = db.BeginTransaction();
        var products = new (string Name, string Barcode, string Size, string Color, long Price, int Stock)[]
        {
            ("هودی دورس دخترانه", "TIYA-DEMO-001", "۴ سال", "صورتی", 485000, 6),
            ("هودی دورس دخترانه", "TIYA-DEMO-002", "۵ سال", "صورتی", 485000, 4),
            ("شلوار جین دخترانه", "TIYA-DEMO-003", "۶ سال", "آبی", 620000, 3),
            ("ست اسپرت بچگانه", "TIYA-DEMO-004", "۵۵", "طوسی", 890000, 2),
            ("بلوز پنبه‌ای", "TIYA-DEMO-005", "۴ سال", "سفید", 315000, 8)
        };
        foreach (var item in products)
        {
            using var product = db.CreateCommand(); product.Transaction = tx;
            product.CommandText = "INSERT INTO products(name,category) VALUES($n,'لباس کودک') RETURNING id";
            product.Parameters.AddWithValue("$n", item.Name);
            var productId = (long)product.ExecuteScalar()!;
            using var variant = db.CreateCommand(); variant.Transaction = tx;
            variant.CommandText = "INSERT INTO variants(product_id,barcode,size,color,sale_price_toman,stock_quantity) VALUES($p,$b,$s,$c,$price,$stock)";
            variant.Parameters.AddWithValue("$p", productId); variant.Parameters.AddWithValue("$b", item.Barcode);
            variant.Parameters.AddWithValue("$s", item.Size); variant.Parameters.AddWithValue("$c", item.Color);
            variant.Parameters.AddWithValue("$price", item.Price); variant.Parameters.AddWithValue("$stock", item.Stock);
            variant.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
