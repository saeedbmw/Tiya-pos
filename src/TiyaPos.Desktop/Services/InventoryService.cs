using Microsoft.Data.Sqlite;
using System.Globalization;

namespace TiyaPos.Services;

public sealed record InventoryRow(long VariantId, long ProductId, string ProductName, string? Category, string Barcode,
    string? Size, string? Color, long SalePrice, long? PurchasePrice, int Stock, int MinimumStock, int DefectiveStock,
    bool IsActive = true)
{
    public string VariantLabel => $"{ProductName} | {Color ?? "-"} | {Size ?? "-"}";
    public bool IsLowStock => Stock <= MinimumStock;
}
public sealed record SupplierRow(long Id, string Name, string? Mobile);
public sealed record InventoryAlertRow(long VariantId, string ProductName, string Barcode, string? Size, string? Color, int Stock, int MinimumStock, int DefectiveStock, int SuggestedPurchaseQuantity, string StatusLabel)
{
    public string VariantLabel => string.Join(" | ", ProductName, Color ?? "-", Size ?? "-");
}
public sealed record PurchaseLineInput(long VariantId, int Quantity, long UnitCostToman);
public enum StockAdjustmentDirection { Increase, Decrease }
public sealed record StockMovementRow(
    long Id, long VariantId, string ProductName, string Barcode, string? Size, string? Color,
    string MovementType, int QuantityDelta, string? ReferenceType, long? ReferenceId,
    string? Note, string CreatedAt, string CreatedBy)
{
    public string MovementTypeLabel => MovementType switch
    {
        "opening" => "موجودی افتتاحیه",
        "purchase" => "ورود خرید",
        "sale" => "فروش",
        "sale_cancelled" => "لغو فاکتور",
        "adjustment" => "اصلاح موجودی",
        "stocktake" => "انبارگردانی",
        "defective_out" => "انتقال به معیوب",
        _ => MovementType
    };
    public string QuantityDisplay => QuantityDelta > 0 ? $"+{QuantityDelta:N0}" : QuantityDelta.ToString("N0");
    public string ReferenceLabel => ReferenceId is null ? (ReferenceType ?? "-") : $"{ReferenceType ?? "سند"} #{ReferenceId.Value}";
}

public sealed class InventoryService(PosDatabase database, UserSession actor)
{
    private readonly PosDatabase _database = database;
    private readonly UserSession _actor = actor ?? throw new ArgumentNullException(nameof(actor));

    private string RequireManager(SqliteConnection db, SqliteTransaction? tx = null)
    {
        if (!_actor.IsManager) throw new UnauthorizedAccessException("فقط مدیر فعال مجاز به دسترسی به اطلاعات و عملیات انبار است.");
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT username FROM app_users WHERE id=$id AND username=$username COLLATE NOCASE AND role='manager' AND is_active=1";
        cmd.Parameters.AddWithValue("$id", _actor.UserId); cmd.Parameters.AddWithValue("$username", _actor.Username);
        var username = cmd.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(username)) throw new UnauthorizedAccessException("نشست مدیر معتبر یا فعال نیست.");
        return username;
    }
    public IReadOnlyList<InventoryRow> Search(string query = "", bool includeInactive = false)
    {
        using var db = _database.OpenConnection(); using var tx = db.BeginTransaction(); RequireManager(db, tx); using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
        SELECT v.id,p.id,p.name,p.category,v.barcode,v.size,v.color,v.sale_price_toman,v.purchase_price_toman,v.stock_quantity,v.min_stock_quantity,v.defective_quantity,v.is_active
        FROM variants v JOIN products p ON p.id=v.product_id
        WHERE ($includeInactive=1 OR (p.is_active=1 AND v.is_active=1))
          AND ($q='' OR p.name LIKE $like OR v.barcode LIKE $like OR COALESCE(v.size,'') LIKE $like OR COALESCE(v.color,'') LIKE $like)
        ORDER BY p.name,v.color,v.size LIMIT 500
        """;
        cmd.Parameters.AddWithValue("$q", query.Trim()); cmd.Parameters.AddWithValue("$like", $"%{query.Trim()}%");
        cmd.Parameters.AddWithValue("$includeInactive", includeInactive ? 1 : 0);
        using var r=cmd.ExecuteReader(); var rows=new List<InventoryRow>();
        while(r.Read()) rows.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.GetInt64(7),r.IsDBNull(8)?null:r.GetInt64(8),r.GetInt32(9),r.GetInt32(10),r.GetInt32(11),r.GetInt32(12)==1));
        return rows;
    }

    public IReadOnlyList<InventoryAlertRow> GetStockAlerts()
    {
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        _ = RequireManager(db, tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT v.id,p.name,v.barcode,v.size,v.color,v.stock_quantity,v.min_stock_quantity,v.defective_quantity
            FROM variants v JOIN products p ON p.id=v.product_id
            WHERE p.is_active=1 AND v.is_active=1
              AND (v.stock_quantity=0 OR v.stock_quantity < v.min_stock_quantity OR v.defective_quantity > 0)
            ORDER BY CASE WHEN v.stock_quantity=0 THEN 0 ELSE 1 END,
                     (v.min_stock_quantity-v.stock_quantity) DESC,p.name,v.color,v.size
            """;
        using var reader = cmd.ExecuteReader();
        var rows = new List<InventoryAlertRow>();
        while (reader.Read())
        {
            var stock = reader.GetInt32(5);
            var minimum = reader.GetInt32(6);
            var defective = reader.GetInt32(7);
            var status = stock == 0
                ? (minimum == 0 ? "\u0627\u062a\u0645\u0627\u0645\u0020\u0645\u0648\u062c\u0648\u062f\u06cc\u061b\u0020\u062d\u062f\u0627\u0642\u0644\u0020\u062a\u0639\u06cc\u06cc\u0646\u0020\u0646\u0634\u062f\u0647" : "\u0627\u062a\u0645\u0627\u0645\u0020\u0645\u0648\u062c\u0648\u062f\u06cc")
                : stock < minimum ? "\u0632\u06cc\u0631\u0020\u062d\u062f\u0627\u0642\u0644\u0020\u0645\u0648\u062c\u0648\u062f\u06cc" : "\u062f\u0627\u0631\u0627\u06cc\u0020\u06a9\u0627\u0644\u0627\u06cc\u0020\u0645\u0639\u06cc\u0648\u0628";
            if (defective > 0 && stock > 0 && stock >= minimum) status = "\u062f\u0627\u0631\u0627\u06cc\u0020\u06a9\u0627\u0644\u0627\u06cc\u0020\u0645\u0639\u06cc\u0648\u0628";
            else if (defective > 0) status += "\u0020\u0648\u0020\u06a9\u0627\u0644\u0627\u06cc\u0020\u0645\u0639\u06cc\u0648\u0628";
            rows.Add(new InventoryAlertRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                stock, minimum, defective, Math.Max(0, minimum - stock), status));
        }
        return rows;
    }
    public IReadOnlyList<StockMovementRow> GetStockCardex(long variantId, DateOnly? fromDate = null, DateOnly? toDate = null)
    {
        if (variantId <= 0) throw new ArgumentOutOfRangeException(nameof(variantId), "شناسه تنوع کالا معتبر نیست.");
        if (fromDate is not null && toDate is not null && toDate < fromDate)
            throw new InvalidOperationException("تاریخ پایان نمی‌تواند قبل از تاریخ شروع باشد.");

        var from = fromDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toExclusive = toDate?.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        _ = RequireManager(db, tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT m.id,m.variant_id,p.name,v.barcode,v.size,v.color,m.movement_type,m.quantity_delta,
                   m.reference_type,m.reference_id,m.note,m.created_at,m.created_by
            FROM stock_movements m
            JOIN variants v ON v.id=m.variant_id
            JOIN products p ON p.id=v.product_id
            WHERE m.variant_id=$variant
              AND ($from IS NULL OR m.created_at >= $from)
              AND ($to IS NULL OR m.created_at < $to)
            ORDER BY m.created_at DESC,m.id DESC
            LIMIT 2000
            """;
        cmd.Parameters.AddWithValue("$variant", variantId);
        cmd.Parameters.AddWithValue("$from", (object?)from ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$to", (object?)toExclusive ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var rows = new List<StockMovementRow>();
        while (reader.Read())
        {
            rows.Add(new StockMovementRow(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6), reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetString(11), reader.GetString(12)));
        }
        return rows;
    }

    public IReadOnlyList<SupplierRow> Suppliers()
    {
        using var db=_database.OpenConnection(); using var tx=db.BeginTransaction(); RequireManager(db,tx); using var cmd=db.CreateCommand(); cmd.Transaction=tx; cmd.CommandText="SELECT id,name,mobile FROM suppliers WHERE is_active=1 ORDER BY name";
        using var r=cmd.ExecuteReader(); var list=new List<SupplierRow>(); while(r.Read()) list.Add(new(r.GetInt64(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2))); return list;
    }

    public long AddSupplier(string name, string? mobile, string? note)
    {
        var normalizedName = name?.Trim() ?? "";
        var normalizedMobile = string.IsNullOrWhiteSpace(mobile) ? null : mobile.Trim();
        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (normalizedName.Length == 0 || normalizedName.Length > 200)
            throw new InvalidOperationException("نام تأمین‌کننده باید بین ۱ تا ۲۰۰ نویسه باشد.");
        if (normalizedMobile?.Length > 50)
            throw new InvalidOperationException("شماره تماس تأمین‌کننده نباید بیش از ۵۰ نویسه باشد.");
        if (normalizedNote?.Length > 500)
            throw new InvalidOperationException("توضیحات تأمین‌کننده نباید بیش از ۵۰۰ نویسه باشد.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO suppliers(name,mobile,note) VALUES($n,$m,$note)";
        cmd.Parameters.AddWithValue("$n", normalizedName);
        cmd.Parameters.AddWithValue("$m", (object?)normalizedMobile ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$note", (object?)normalizedNote ?? DBNull.Value);
        cmd.CommandText += "; SELECT last_insert_rowid();";
        var id = (long)cmd.ExecuteScalar()!;
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'supplier.created','supplier',$id,$d)";
            audit.Parameters.AddWithValue("$a", actorName);
            audit.Parameters.AddWithValue("$id", id.ToString());
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { name = normalizedName }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
        return id;
    }

    public long AddProduct(string name, string? category, string barcode, string? size, string? color,
        long salePrice, long? purchasePrice, int openingStock, int minimumStock)
    {
        var normalizedName = name?.Trim() ?? "";
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        var normalizedBarcode = barcode?.Trim() ?? "";
        var normalizedSize = string.IsNullOrWhiteSpace(size) ? null : size.Trim();
        var normalizedColor = string.IsNullOrWhiteSpace(color) ? null : color.Trim();
        if (normalizedName.Length == 0 || normalizedName.Length > 200 || normalizedBarcode.Length == 0 || normalizedBarcode.Length > 100)
            throw new InvalidOperationException("نام کالا باید حداکثر ۲۰۰ و بارکد حداکثر ۱۰۰ نویسه باشد.");
        if (normalizedCategory?.Length > 100)
            throw new InvalidOperationException("دسته‌بندی کالا نباید بیش از ۱۰۰ نویسه باشد.");
        if (normalizedSize?.Length > 50 || normalizedColor?.Length > 50)
            throw new InvalidOperationException("سایز و رنگ نباید بیش از ۵۰ نویسه باشند.");
        if (salePrice < 0 || purchasePrice < 0 || openingStock < 0 || minimumStock < 0)
            throw new InvalidOperationException("قیمت و موجودی نمی‌توانند منفی باشند.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        using var p = db.CreateCommand();
        p.Transaction = tx;
        p.CommandText = "INSERT INTO products(name,category) VALUES($n,$c)";
        p.Parameters.AddWithValue("$n", normalizedName);
        p.Parameters.AddWithValue("$c", (object?)normalizedCategory ?? DBNull.Value);
        p.CommandText += "; SELECT last_insert_rowid();";
        var productId = (long)p.ExecuteScalar()!;
        using var v = db.CreateCommand();
        v.Transaction = tx;
        v.CommandText = "INSERT INTO variants(product_id,barcode,size,color,sale_price_toman,purchase_price_toman,stock_quantity,min_stock_quantity) VALUES($p,$b,$s,$c,$sp,$pp,$st,$min)";
        v.Parameters.AddWithValue("$p", productId);
        v.Parameters.AddWithValue("$b", normalizedBarcode);
        v.Parameters.AddWithValue("$s", (object?)normalizedSize ?? DBNull.Value);
        v.Parameters.AddWithValue("$c", (object?)normalizedColor ?? DBNull.Value);
        v.Parameters.AddWithValue("$sp", salePrice);
        v.Parameters.AddWithValue("$pp", (object?)purchasePrice ?? DBNull.Value);
        v.Parameters.AddWithValue("$st", openingStock);
        v.Parameters.AddWithValue("$min", minimumStock);
        v.CommandText += "; SELECT last_insert_rowid();";
        var variantId = (long)v.ExecuteScalar()!;
        if (openingStock > 0)
        {
            using var movement = db.CreateCommand();
            movement.Transaction = tx;
            movement.CommandText = "INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note,created_by) VALUES($v,'opening',$q,'variant',$v,'موجودی افتتاحیه',$a)";
            movement.Parameters.AddWithValue("$v", variantId);
            movement.Parameters.AddWithValue("$q", openingStock);
            movement.Parameters.AddWithValue("$a", actorName);
            movement.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'product.created','variant',$v,$d)";
            audit.Parameters.AddWithValue("$a", actorName);
            audit.Parameters.AddWithValue("$v", variantId.ToString());
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { name = normalizedName, barcode = normalizedBarcode }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
        return variantId;
    }
    public void UpdateProductDetails(long productId, string name, string? category)
    {
        if (productId <= 0) throw new InvalidOperationException("شناسه کالا معتبر نیست.");
        var normalizedName = name?.Trim() ?? "";
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        if (normalizedName.Length == 0 || normalizedName.Length > 200)
            throw new InvalidOperationException("نام کالا الزامی است و حداکثر ۲۰۰ نویسه دارد.");
        if (normalizedCategory?.Length > 100)
            throw new InvalidOperationException("دسته‌بندی نمی‌تواند بیشتر از ۱۰۰ نویسه باشد.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        string oldName;
        string? oldCategory;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT name,category FROM products WHERE id=$id";
            read.Parameters.AddWithValue("$id", productId);
            using var reader = read.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("کالا پیدا نشد.");
            oldName = reader.GetString(0);
            oldCategory = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        if (oldName == normalizedName && oldCategory == normalizedCategory) { tx.Commit(); return; }
        using (var update = db.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE products SET name=$name,category=$category WHERE id=$id AND is_active=1";
            update.Parameters.AddWithValue("$name", normalizedName);
            update.Parameters.AddWithValue("$category", (object?)normalizedCategory ?? DBNull.Value);
            update.Parameters.AddWithValue("$id", productId);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("کالا فعال نیست یا قابل ویرایش نیست.");
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'product.updated','product',$id,$details)";
            audit.Parameters.AddWithValue("$actor", actorName);
            audit.Parameters.AddWithValue("$id", productId.ToString());
            audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { before = new { name = oldName, category = oldCategory }, after = new { name = normalizedName, category = normalizedCategory } }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void UpdateVariantDetails(long variantId, string barcode, string? size, string? color,
        long salePriceToman, long? purchasePriceToman, int minimumStock)
    {
        if (variantId <= 0) throw new InvalidOperationException("شناسه تنوع معتبر نیست.");
        var normalizedBarcode = barcode?.Trim() ?? "";
        var normalizedSize = string.IsNullOrWhiteSpace(size) ? null : size.Trim();
        var normalizedColor = string.IsNullOrWhiteSpace(color) ? null : color.Trim();
        if (normalizedBarcode.Length == 0 || normalizedBarcode.Length > 100)
            throw new InvalidOperationException("بارکد الزامی است و حداکثر ۱۰۰ نویسه دارد.");
        if (salePriceToman < 0 || purchasePriceToman < 0 || minimumStock < 0)
            throw new InvalidOperationException("قیمت‌ها و حداقل موجودی نمی‌توانند منفی باشند.");
        if (normalizedSize?.Length > 50 || normalizedColor?.Length > 50)
            throw new InvalidOperationException("سایز و رنگ نمی‌توانند بیشتر از ۵۰ نویسه باشند.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        object before;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT barcode,size,color,sale_price_toman,purchase_price_toman,min_stock_quantity FROM variants WHERE id=$id AND is_active=1";
            read.Parameters.AddWithValue("$id", variantId);
            using var reader = read.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("تنوع فعال پیدا نشد.");
            before = new
            {
                barcode = reader.GetString(0), size = reader.IsDBNull(1) ? null : reader.GetString(1),
                color = reader.IsDBNull(2) ? null : reader.GetString(2), salePriceToman = reader.GetInt64(3),
                purchasePriceToman = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4), minimumStock = reader.GetInt32(5)
            };
        }
        try
        {
            using var update = db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE variants SET barcode=$barcode,size=$size,color=$color,sale_price_toman=$sale,
                    purchase_price_toman=$purchase,min_stock_quantity=$minimum WHERE id=$id AND is_active=1
                """;
            update.Parameters.AddWithValue("$barcode", normalizedBarcode);
            update.Parameters.AddWithValue("$size", (object?)normalizedSize ?? DBNull.Value);
            update.Parameters.AddWithValue("$color", (object?)normalizedColor ?? DBNull.Value);
            update.Parameters.AddWithValue("$sale", salePriceToman);
            update.Parameters.AddWithValue("$purchase", (object?)purchasePriceToman ?? DBNull.Value);
            update.Parameters.AddWithValue("$minimum", minimumStock);
            update.Parameters.AddWithValue("$id", variantId);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("تنوع فعال نیست یا قابل ویرایش نیست.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("این بارکد قبلاً برای تنوع دیگری ثبت شده است.", ex);
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,'variant.updated','variant',$id,$details)";
            audit.Parameters.AddWithValue("$actor", actorName);
            audit.Parameters.AddWithValue("$id", variantId.ToString());
            audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new
            {
                before,
                after = new { barcode = normalizedBarcode, size = normalizedSize, color = normalizedColor, salePriceToman, purchasePriceToman, minimumStock }
            }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SetVariantActive(long variantId, bool isActive, string? reason = null)
    {
        if (variantId <= 0) throw new InvalidOperationException("شناسه تنوع معتبر نیست.");
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (normalizedReason?.Length > 300) throw new InvalidOperationException("شرح عملیات نمی‌تواند بیشتر از ۳۰۰ نویسه باشد.");
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        int current;
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT is_active FROM variants WHERE id=$id";
            read.Parameters.AddWithValue("$id", variantId);
            var value = read.ExecuteScalar();
            if (value is null) throw new InvalidOperationException("تنوع پیدا نشد.");
            current = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        if (current == (isActive ? 1 : 0)) { tx.Commit(); return; }
        using (var update = db.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE variants SET is_active=$active WHERE id=$id";
            update.Parameters.AddWithValue("$active", isActive ? 1 : 0);
            update.Parameters.AddWithValue("$id", variantId);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("تغییر وضعیت تنوع انجام نشد.");
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($actor,$action,'variant',$id,$details)";
            audit.Parameters.AddWithValue("$actor", actorName);
            audit.Parameters.AddWithValue("$action", isActive ? "variant.activated" : "variant.deactivated");
            audit.Parameters.AddWithValue("$id", variantId.ToString());
            audit.Parameters.AddWithValue("$details", System.Text.Json.JsonSerializer.Serialize(new { wasActive = current == 1, isActive, reason = normalizedReason }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public long ReceivePurchase(long? supplierId, string? invoiceNumber, IReadOnlyCollection<PurchaseLineInput> lines,
        string? note, string operationKey)
    {
        var normalizedOperationKey = operationKey?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedOperationKey) || normalizedOperationKey.Length > 128)
            throw new InvalidOperationException("شناسه یکتای رسید خرید الزامی است و نباید بیشتر از ۱۲۸ نویسه باشد.");
        if (lines is null || lines.Count == 0)
            throw new InvalidOperationException("رسید خرید باید حداقل یک قلم داشته باشد.");
        if (lines.Any(x => x is null))
            throw new InvalidOperationException("رسید خرید شامل قلم نامعتبر است.");
        if (lines.Any(x => x.VariantId <= 0 || x.Quantity < 1 || x.UnitCostToman < 0))
            throw new InvalidOperationException("تنوع، تعداد یا قیمت خرید یکی از اقلام معتبر نیست.");
        if (lines.GroupBy(x => x.VariantId).Any(g => g.Count() > 1))
            throw new InvalidOperationException("تنوع تکراری در خرید وجود دارد؛ اقلام را ادغام کنید.");

        var normalizedInvoice = string.IsNullOrWhiteSpace(invoiceNumber) ? null : invoiceNumber.Trim();
        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        long total = 0;
        try
        {
            foreach (var line in lines)
                total = checked(total + checked((long)line.Quantity * line.UnitCostToman));
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException("مبلغ کل رسید خرید از محدوده مجاز بیشتر است.", ex);
        }
        var requestedLines = lines.OrderBy(x => x.VariantId).ToArray();

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);

        // An operation key is a durable idempotency key, not merely a receipt lookup.
        // Replay is allowed only when the complete business payload matches.
        using (var prior = db.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText = "SELECT id,supplier_id,invoice_number,total_toman,note FROM purchase_receipts WHERE operation_key=$k";
            prior.Parameters.AddWithValue("$k", normalizedOperationKey);
            using var reader = prior.ExecuteReader();
            if (reader.Read())
            {
                var priorId = reader.GetInt64(0);
                long? priorSupplier = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                var priorInvoice = reader.IsDBNull(2) ? null : reader.GetString(2);
                var priorTotal = reader.GetInt64(3);
                var priorNote = reader.IsDBNull(4) ? null : reader.GetString(4);
                reader.Close();

                var priorLines = new List<PurchaseLineInput>();
                using (var old = db.CreateCommand())
                {
                    old.Transaction = tx;
                    old.CommandText = "SELECT variant_id,quantity,unit_cost_toman FROM purchase_receipt_lines WHERE receipt_id=$r ORDER BY variant_id";
                    old.Parameters.AddWithValue("$r", priorId);
                    using var oldReader = old.ExecuteReader();
                    while (oldReader.Read())
                        priorLines.Add(new PurchaseLineInput(oldReader.GetInt64(0), oldReader.GetInt32(1), oldReader.GetInt64(2)));
                }

                var sameLines = priorLines.SequenceEqual(requestedLines);
                if (priorSupplier != supplierId || priorInvoice != normalizedInvoice || priorTotal != total ||
                    priorNote != normalizedNote || !sameLines)
                    throw new InvalidOperationException("این شناسه عملیات قبلاً برای رسیدی با اطلاعات متفاوت استفاده شده است. پیش‌نویس را بررسی کنید.");

                tx.Commit();
                return priorId;
            }
        }

        if (supplierId is long supplier)
        {
            using var supplierCheck = db.CreateCommand();
            supplierCheck.Transaction = tx;
            supplierCheck.CommandText = "SELECT 1 FROM suppliers WHERE id=$s AND is_active=1";
            supplierCheck.Parameters.AddWithValue("$s", supplier);
            if (supplierCheck.ExecuteScalar() is null)
                throw new InvalidOperationException("تأمین‌کننده انتخاب‌شده وجود ندارد یا غیرفعال است.");
        }

        // Validate every variant before writing the receipt header.
        foreach (var line in requestedLines)
        {
            using var check = db.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM variants WHERE id=$id AND is_active=1";
            check.Parameters.AddWithValue("$id", line.VariantId);
            if (check.ExecuteScalar() is null)
                throw new InvalidOperationException("یکی از تنوع‌های خرید وجود ندارد یا غیرفعال است.");
        }

        long receiptId;
        using (var head = db.CreateCommand())
        {
            head.Transaction = tx;
            head.CommandText = "INSERT INTO purchase_receipts(operation_key,supplier_id,invoice_number,total_toman,note,created_by) VALUES($k,$s,$i,$t,$n,$a)";
            head.Parameters.AddWithValue("$k", normalizedOperationKey);
            head.Parameters.AddWithValue("$s", (object?)supplierId ?? DBNull.Value);
            head.Parameters.AddWithValue("$i", (object?)normalizedInvoice ?? DBNull.Value);
            head.Parameters.AddWithValue("$t", total);
            head.Parameters.AddWithValue("$n", (object?)normalizedNote ?? DBNull.Value);
            head.Parameters.AddWithValue("$a", actorName);
            head.CommandText += "; SELECT last_insert_rowid();";
            receiptId = (long)head.ExecuteScalar()!;
        }

        if (supplierId is long supplierIdValue && total > 0)
        {
            using var ledger = db.CreateCommand();
            ledger.Transaction = tx;
            ledger.CommandText = "INSERT INTO supplier_ledger(supplier_id,receipt_id,entry_type,amount_toman,note,created_by) VALUES($s,$r,'purchase',$a,'بدهی ناشی از خرید',$u)";
            ledger.Parameters.AddWithValue("$s", supplierIdValue);
            ledger.Parameters.AddWithValue("$r", receiptId);
            ledger.Parameters.AddWithValue("$a", total);
            ledger.Parameters.AddWithValue("$u", actorName);
            ledger.ExecuteNonQuery();
        }

        foreach (var line in requestedLines)
        {
            var lineTotal = checked((long)line.Quantity * line.UnitCostToman);
            using (var item = db.CreateCommand())
            {
                item.Transaction = tx;
                item.CommandText = "INSERT INTO purchase_receipt_lines(receipt_id,variant_id,quantity,unit_cost_toman,line_total_toman) VALUES($r,$v,$q,$c,$t)";
                item.Parameters.AddWithValue("$r", receiptId);
                item.Parameters.AddWithValue("$v", line.VariantId);
                item.Parameters.AddWithValue("$q", line.Quantity);
                item.Parameters.AddWithValue("$c", line.UnitCostToman);
                item.Parameters.AddWithValue("$t", lineTotal);
                item.ExecuteNonQuery();
            }
            using (var stock = db.CreateCommand())
            {
                stock.Transaction = tx;
                stock.CommandText = "UPDATE variants SET stock_quantity=stock_quantity+$q,purchase_price_toman=$cost WHERE id=$v AND is_active=1 AND stock_quantity <= 2147483647-$q";
                stock.Parameters.AddWithValue("$q", line.Quantity);
                stock.Parameters.AddWithValue("$cost", line.UnitCostToman);
                stock.Parameters.AddWithValue("$v", line.VariantId);
                if (stock.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("افزایش موجودی انجام نشد؛ تنوع غیرفعال شده یا مقدار موجودی از حد مجاز عبور می‌کند.");
            }
            using (var move = db.CreateCommand())
            {
                move.Transaction = tx;
                move.CommandText = "INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note,created_by) VALUES($v,'purchase',$q,'purchase',$r,'ورود از رسید خرید',$a)";
                move.Parameters.AddWithValue("$v", line.VariantId);
                move.Parameters.AddWithValue("$q", line.Quantity);
                move.Parameters.AddWithValue("$r", receiptId);
                move.Parameters.AddWithValue("$a", actorName);
                move.ExecuteNonQuery();
            }
        }

        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'purchase_received','purchase_receipt',$id,$d)";
            audit.Parameters.AddWithValue("$a", actorName);
            audit.Parameters.AddWithValue("$id", receiptId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { total, lines = requestedLines.Length, supplierId }));
            audit.ExecuteNonQuery();
        }

        tx.Commit();
        return receiptId;
    }

    public void AdjustStock(long variantId, int quantity, StockAdjustmentDirection direction,
        string reasonCategory, string? note, string operationKey)
    {
        if (quantity <= 0) throw new InvalidOperationException("تعداد اصلاح باید عددی مثبت و بزرگ‌تر از صفر باشد.");
        if (direction is not (StockAdjustmentDirection.Increase or StockAdjustmentDirection.Decrease))
            throw new InvalidOperationException("نوع عملیات افزایش یا کاهش موجودی معتبر نیست.");
        var category = reasonCategory?.Trim();
        var allowedCategories = new HashSet<string>(StringComparer.Ordinal)
        {
            "کسری انبار", "مفقودی", "آسیب/معیوب", "اصلاح ثبت قبلی", "مصرف داخلی", "سایر"
        };
        if (string.IsNullOrWhiteSpace(category) || !allowedCategories.Contains(category))
            throw new InvalidOperationException("علت اصلاح موجودی را از فهرست معتبر انتخاب کنید.");
        var detail = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (category == "سایر" && detail is null)
            throw new InvalidOperationException("برای علت «سایر»، توضیح تکمیلی الزامی است.");
        if (detail is not null && detail.Length > 500)
            throw new InvalidOperationException("توضیح اصلاح موجودی نباید بیشتر از ۵۰۰ نویسه باشد.");

        var delta = direction == StockAdjustmentDirection.Increase ? quantity : -quantity;
        var reason = detail is null ? category : $"{category}: {detail}";
        AdjustStock(variantId, delta, reason, operationKey, category);
    }

    public void AdjustStock(long variantId,int delta,string reason)
        => AdjustStock(variantId,delta,reason,Guid.NewGuid().ToString("N"));

    public void AdjustStock(long variantId,int delta,string reason,string operationKey,string? reasonCategory = null)
    {
        var normalizedKey=operationKey?.Trim();
        if(string.IsNullOrWhiteSpace(normalizedKey)||normalizedKey.Length>128) throw new InvalidOperationException("شناسه یکتای اصلاح موجودی الزامی است.");
        var normalizedReason=string.IsNullOrWhiteSpace(reason)?null:reason.Trim();
        var normalizedCategory=string.IsNullOrWhiteSpace(reasonCategory)?null:reasonCategory.Trim();
        if(delta==0||normalizedReason is null) throw new InvalidOperationException("مقدار تغییر و علت آن الزامی است.");
        if(normalizedCategory is not null && normalizedCategory.Length>100) throw new InvalidOperationException("دسته‌بندی علت اصلاح موجودی معتبر نیست.");
        using var db=_database.OpenConnection(); using var tx=db.BeginTransaction(); var actorName=RequireManager(db,tx);
        using(var prior=db.CreateCommand())
        {
            prior.Transaction=tx; prior.CommandText="SELECT variant_id,quantity_delta,reason,reason_category FROM stock_adjustments WHERE operation_key=$k";
            prior.Parameters.AddWithValue("$k",normalizedKey); using var reader=prior.ExecuteReader();
            if(reader.Read())
            {
                var priorCategory=reader.IsDBNull(3)?null:reader.GetString(3);
                var same=reader.GetInt64(0)==variantId && reader.GetInt32(1)==delta &&
                    reader.GetString(2)==normalizedReason && string.Equals(priorCategory,normalizedCategory,StringComparison.Ordinal);
                if(!same) throw new InvalidOperationException("این شناسه عملیات قبلاً برای اصلاح موجودی با اطلاعات متفاوت استفاده شده است.");
                reader.Close(); tx.Commit(); return;
            }
        }
        using(var update=db.CreateCommand())
        {
            update.Transaction=tx; update.CommandText="UPDATE variants SET stock_quantity=stock_quantity+$d WHERE id=$id AND is_active=1 AND stock_quantity+$d BETWEEN 0 AND 2147483647";
            update.Parameters.AddWithValue("$d",delta); update.Parameters.AddWithValue("$id",variantId);
            if(update.ExecuteNonQuery()!=1) throw new InvalidOperationException("تنوع پیدا نشد یا موجودی برای این تغییر کافی نیست.");
        }
        using(var record=db.CreateCommand())
        {
            record.Transaction=tx; record.CommandText="INSERT INTO stock_adjustments(operation_key,variant_id,quantity_delta,reason,reason_category,created_by) VALUES($k,$v,$d,$r,$c,$a)";
            record.Parameters.AddWithValue("$k",normalizedKey); record.Parameters.AddWithValue("$v",variantId); record.Parameters.AddWithValue("$d",delta);
            record.Parameters.AddWithValue("$r",normalizedReason); record.Parameters.AddWithValue("$c",(object?)normalizedCategory??DBNull.Value);
            record.Parameters.AddWithValue("$a",actorName); record.ExecuteNonQuery();
        }
        using(var move=db.CreateCommand())
        {
            move.Transaction=tx; move.CommandText="INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,note,created_by) VALUES($id,'adjustment',$d,'manual',$n,$a)";
            move.Parameters.AddWithValue("$id",variantId); move.Parameters.AddWithValue("$d",delta); move.Parameters.AddWithValue("$n",normalizedReason); move.Parameters.AddWithValue("$a",actorName); move.ExecuteNonQuery();
        }
        using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx; audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'stock_adjusted','variant',$id,$d)";
            audit.Parameters.AddWithValue("$a",actorName); audit.Parameters.AddWithValue("$id",variantId.ToString());
            audit.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(new{delta,reason=normalizedReason,reasonCategory=normalizedCategory,operationKey=normalizedKey})); audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public long SupplierBalance(long supplierId)
    {
        using var db=_database.OpenConnection(); using var tx=db.BeginTransaction(); RequireManager(db,tx); using var cmd=db.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="SELECT COALESCE(SUM(CASE WHEN entry_type='purchase' THEN amount_toman ELSE -amount_toman END),0) FROM supplier_ledger WHERE supplier_id=$s";
        cmd.Parameters.AddWithValue("$s",supplierId); return Convert.ToInt64(cmd.ExecuteScalar()??0L);
    }

    private static string? NormalizePersianCheckDueDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = new System.Text.StringBuilder(value.Length);
        foreach (var source in value.Trim())
        {
            var digit = source switch
            {
                >= '\u06F0' and <= '\u06F9' => (char)('0' + source - '\u06F0'),
                >= '\u0660' and <= '\u0669' => (char)('0' + source - '\u0660'),
                _ => source
            };
            if (digit is >= '0' and <= '9') normalized.Append(digit);
            else if (digit is '/' or '-') normalized.Append('/');
            else if (char.IsWhiteSpace(digit)) continue;
            else throw new InvalidOperationException("تاریخ سررسید چک باید به‌صورت شمسی و با قالب سال/ماه/روز وارد شود.");
        }

        var parts = normalized.ToString().Split('/');
        if (parts.Length != 3 || parts[0].Length != 4 ||
            !int.TryParse(parts[0], out var year) ||
            !int.TryParse(parts[1], out var month) ||
            !int.TryParse(parts[2], out var day))
            throw new InvalidOperationException("قالب تاریخ سررسید معتبر نیست؛ نمونه: ۱۴۰۵/۱۰/۱۱.");

        if (year >= 1700)
        {
            if (!DateOnly.TryParseExact($"{year:0000}-{month:00}-{day:00}", "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var gregorianDate))
                throw new InvalidOperationException("تاریخ میلادی واردشده معتبر نیست.");
            return gregorianDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        try
        {
            _ = new PersianCalendar().ToDateTime(year, month, day, 0, 0, 0, 0);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new InvalidOperationException("تاریخ سررسید واردشده در تقویم شمسی معتبر نیست.");
        }

        return $"{year:0000}/{month:00}/{day:00}";
    }

    public long RecordSupplierPaymentSplit(long supplierId, long totalAmount, int cashPercent, string? checkReference,
        string? checkDueDate, string? checkImagePath, string? note, string operationKey)
    {
        var key = operationKey?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new InvalidOperationException("شناسه یکتای پرداخت الزامی است.");
        if (totalAmount <= 0) throw new InvalidOperationException("مبلغ پرداخت باید بیشتر از صفر باشد.");
        if (cashPercent is < 0 or > 100) throw new InvalidOperationException("درصد نقدی باید بین صفر تا صد باشد.");
        var cashAmount = checked((long)Math.Round(totalAmount * (cashPercent / 100m), MidpointRounding.AwayFromZero));
        var checkAmount = totalAmount - cashAmount;
        var normalizedReference = string.IsNullOrWhiteSpace(checkReference) ? null : checkReference.Trim();
        var normalizedDueDate = NormalizePersianCheckDueDate(checkDueDate);
        var normalizedImage = string.IsNullOrWhiteSpace(checkImagePath) ? null : checkImagePath.Trim();
        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (checkAmount > 0 && (string.IsNullOrWhiteSpace(normalizedReference) || string.IsNullOrWhiteSpace(normalizedDueDate)))
            throw new InvalidOperationException("برای بخش پرداخت با چک، شماره چک و تاریخ سررسید الزامی است.");
        if (checkAmount == 0 && (normalizedReference is not null || normalizedDueDate is not null || normalizedImage is not null))
            throw new InvalidOperationException("وقتی مبلغ چک صفر است، اطلاعات چک نباید وارد شود.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        using (var prior = db.CreateCommand())
        {
            prior.Transaction = tx;
            prior.CommandText = "SELECT supplier_id,total_amount_toman,cash_amount_toman,check_amount_toman,check_reference,check_due_date,check_image_path,note,cash_payment_id,check_payment_id FROM supplier_payment_batches WHERE operation_key=$k";
            prior.Parameters.AddWithValue("$k", key);
            using var reader = prior.ExecuteReader();
            if (reader.Read())
            {
                var same = reader.GetInt64(0) == supplierId && reader.GetInt64(1) == totalAmount &&
                    reader.GetInt64(2) == cashAmount && reader.GetInt64(3) == checkAmount &&
                    (reader.IsDBNull(4) ? null : reader.GetString(4)) == normalizedReference &&
                    (reader.IsDBNull(5) ? null : reader.GetString(5)) == normalizedDueDate &&
                    (reader.IsDBNull(6) ? null : reader.GetString(6)) == normalizedImage &&
                    (reader.IsDBNull(7) ? null : reader.GetString(7)) == normalizedNote;
                var paymentId = !reader.IsDBNull(8) ? reader.GetInt64(8) : reader.GetInt64(9);
                if (!same) throw new InvalidOperationException("این شناسه عملیات قبلاً با اطلاعات پرداخت متفاوت استفاده شده است.");
                reader.Close(); tx.Commit(); return paymentId;
            }
        }
        using (var balance = db.CreateCommand())
        {
            balance.Transaction = tx;
            balance.CommandText = "SELECT COALESCE(SUM(CASE WHEN entry_type='purchase' THEN amount_toman ELSE -amount_toman END),0) FROM supplier_ledger WHERE supplier_id=$s";
            balance.Parameters.AddWithValue("$s", supplierId);
            if (Convert.ToInt64(balance.ExecuteScalar() ?? 0L) < totalAmount)
                throw new InvalidOperationException("مبلغ پرداخت از بدهی باز تأمین‌کننده بیشتر است.");
        }
        long? cashPaymentId = null, checkPaymentId = null;
        long InsertPayment(long amount, string method, string? reference, string? dueDate, string? image, string? paymentNote, string status)
        {
            using var payment = db.CreateCommand(); payment.Transaction = tx;
            payment.CommandText = "INSERT INTO supplier_payments(supplier_id,amount_toman,method,reference,check_due_date,check_image_path,status,note,created_by,operation_key) VALUES($s,$a,$m,$r,$d,$i,$st,$n,$u,NULL); SELECT last_insert_rowid();";
            payment.Parameters.AddWithValue("$s", supplierId); payment.Parameters.AddWithValue("$a", amount);
            payment.Parameters.AddWithValue("$m", method); payment.Parameters.AddWithValue("$r", (object?)reference ?? DBNull.Value);
            payment.Parameters.AddWithValue("$d", (object?)dueDate ?? DBNull.Value); payment.Parameters.AddWithValue("$i", (object?)image ?? DBNull.Value);
            payment.Parameters.AddWithValue("$st", status); payment.Parameters.AddWithValue("$n", (object?)paymentNote ?? DBNull.Value);
            payment.Parameters.AddWithValue("$u", actorName);
            var id = Convert.ToInt64(payment.ExecuteScalar());
            using var ledger = db.CreateCommand(); ledger.Transaction = tx;
            ledger.CommandText = "INSERT INTO supplier_ledger(supplier_id,payment_id,entry_type,amount_toman,note,created_by) VALUES($s,$p,'payment',$a,$n,$u)";
            ledger.Parameters.AddWithValue("$s", supplierId); ledger.Parameters.AddWithValue("$p", id);
            ledger.Parameters.AddWithValue("$a", amount); ledger.Parameters.AddWithValue("$n", method == "چک" ? "پرداخت با چک صادرشده" : "پرداخت نقدی");
            ledger.Parameters.AddWithValue("$u", actorName); ledger.ExecuteNonQuery();
            return id;
        }
        if (cashAmount > 0) cashPaymentId = InsertPayment(cashAmount, "نقدی", null, null, null, normalizedNote, "ثبت_شده");
        if (checkAmount > 0) checkPaymentId = InsertPayment(checkAmount, "چک", normalizedReference, normalizedDueDate, normalizedImage, normalizedNote, "صادر_شده");
        using (var batch = db.CreateCommand())
        {
            batch.Transaction = tx;
            batch.CommandText = "INSERT INTO supplier_payment_batches(operation_key,supplier_id,total_amount_toman,cash_amount_toman,check_amount_toman,check_reference,check_due_date,check_image_path,note,cash_payment_id,check_payment_id) VALUES($k,$s,$t,$c,$h,$r,$d,$i,$n,$cp,$hp)";
            batch.Parameters.AddWithValue("$k", key); batch.Parameters.AddWithValue("$s", supplierId);
            batch.Parameters.AddWithValue("$t", totalAmount); batch.Parameters.AddWithValue("$c", cashAmount);
            batch.Parameters.AddWithValue("$h", checkAmount); batch.Parameters.AddWithValue("$r", (object?)normalizedReference ?? DBNull.Value);
            batch.Parameters.AddWithValue("$d", (object?)normalizedDueDate ?? DBNull.Value); batch.Parameters.AddWithValue("$i", (object?)normalizedImage ?? DBNull.Value);
            batch.Parameters.AddWithValue("$n", (object?)normalizedNote ?? DBNull.Value);
            batch.Parameters.AddWithValue("$cp", (object?)cashPaymentId ?? DBNull.Value); batch.Parameters.AddWithValue("$hp", (object?)checkPaymentId ?? DBNull.Value);
            batch.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($u,'supplier_payment_recorded','supplier',$s,$d)";
            audit.Parameters.AddWithValue("$u", actorName); audit.Parameters.AddWithValue("$s", supplierId.ToString());
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { totalAmount, cashAmount, checkAmount, cashPercent, cashPaymentId, checkPaymentId, operationKey = key }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
        return cashPaymentId ?? checkPaymentId!.Value;
    }

    public long RecordSupplierPayment(long supplierId,long amount,string method,string? reference,string? checkDueDate,string? checkImagePath,string? note)
        => RecordSupplierPayment(supplierId,amount,method,reference,checkDueDate,checkImagePath,note,Guid.NewGuid().ToString("N"));

    public long RecordSupplierPayment(long supplierId,long amount,string method,string? reference,string? checkDueDate,string? checkImagePath,string? note,string operationKey)
    {
        var normalizedOperationKey=operationKey?.Trim();
        if(string.IsNullOrWhiteSpace(normalizedOperationKey)||normalizedOperationKey.Length>128)
            throw new InvalidOperationException("شناسه یکتای پرداخت الزامی است و نباید بیشتر از ۱۲۸ نویسه باشد.");
        if(amount<=0) throw new InvalidOperationException("مبلغ پرداخت باید بیشتر از صفر باشد.");
        if(method is not ("نقدی" or "کارت‌به‌کارت" or "چک")) throw new InvalidOperationException("روش پرداخت معتبر نیست.");
        if(method=="چک" && (string.IsNullOrWhiteSpace(reference)||string.IsNullOrWhiteSpace(checkDueDate))) throw new InvalidOperationException("شماره چک و تاریخ سررسید الزامی است.");
        if(method!="چک" && (!string.IsNullOrWhiteSpace(checkDueDate)||!string.IsNullOrWhiteSpace(checkImagePath)))
            throw new InvalidOperationException("تاریخ سررسید و تصویر چک فقط برای روش پرداخت چک مجاز است.");
        var normalizedReference=string.IsNullOrWhiteSpace(reference)?null:reference.Trim();
        var normalizedDueDate=NormalizePersianCheckDueDate(checkDueDate);
        var normalizedImage=string.IsNullOrWhiteSpace(checkImagePath)?null:checkImagePath.Trim();
        var normalizedNote=string.IsNullOrWhiteSpace(note)?null:note.Trim();
        using var db=_database.OpenConnection(); using var tx=db.BeginTransaction(); var actorName=RequireManager(db,tx);
        using(var prior=db.CreateCommand())
        {
            prior.Transaction=tx;
            prior.CommandText="SELECT id,supplier_id,amount_toman,method,reference,check_due_date,check_image_path,note FROM supplier_payments WHERE operation_key=$k";
            prior.Parameters.AddWithValue("$k",normalizedOperationKey);
            using var reader=prior.ExecuteReader();
            if(reader.Read())
            {
                var priorId=reader.GetInt64(0); var priorSupplier=reader.GetInt64(1); var priorAmount=reader.GetInt64(2);
                var priorMethod=reader.GetString(3); var priorReference=reader.IsDBNull(4)?null:reader.GetString(4);
                var priorDueDate=reader.IsDBNull(5)?null:reader.GetString(5); var priorImage=reader.IsDBNull(6)?null:reader.GetString(6);
                var priorNote=reader.IsDBNull(7)?null:reader.GetString(7);
                if(priorSupplier!=supplierId||priorAmount!=amount||priorMethod!=method||priorReference!=normalizedReference||
                    priorDueDate!=normalizedDueDate||priorImage!=normalizedImage||priorNote!=normalizedNote)
                    throw new InvalidOperationException("این شناسه عملیات قبلاً برای پرداختی با اطلاعات متفاوت استفاده شده است.");
                reader.Close(); tx.Commit(); return priorId;
            }
        }
        using(var balance=db.CreateCommand())
        {
            balance.Transaction=tx; balance.CommandText="SELECT COALESCE(SUM(CASE WHEN entry_type='purchase' THEN amount_toman ELSE -amount_toman END),0) FROM supplier_ledger WHERE supplier_id=$s";
            balance.Parameters.AddWithValue("$s",supplierId); var outstanding=Convert.ToInt64(balance.ExecuteScalar()??0L);
            if(outstanding<amount) throw new InvalidOperationException("مبلغ پرداخت از بدهی باز تأمین‌کننده بیشتر است.");
        }
        using var pay=db.CreateCommand(); pay.Transaction=tx;
        pay.CommandText="INSERT INTO supplier_payments(supplier_id,amount_toman,method,reference,check_due_date,check_image_path,status,note,created_by,operation_key) VALUES($s,$a,$m,$r,$d,$i,$st,$n,$u,$k); SELECT last_insert_rowid();";
        pay.Parameters.AddWithValue("$s",supplierId); pay.Parameters.AddWithValue("$a",amount); pay.Parameters.AddWithValue("$m",method);
        pay.Parameters.AddWithValue("$r",(object?)normalizedReference??DBNull.Value); pay.Parameters.AddWithValue("$d",(object?)normalizedDueDate??DBNull.Value);
        pay.Parameters.AddWithValue("$i",(object?)normalizedImage??DBNull.Value); pay.Parameters.AddWithValue("$st",method=="چک"?"صادر_شده":"ثبت_شده");
        pay.Parameters.AddWithValue("$n",(object?)normalizedNote??DBNull.Value); pay.Parameters.AddWithValue("$u",actorName); pay.Parameters.AddWithValue("$k",normalizedOperationKey);
        var paymentId=(long)pay.ExecuteScalar()!;
        using(var ledger=db.CreateCommand())
        {
            ledger.Transaction=tx; ledger.CommandText="INSERT INTO supplier_ledger(supplier_id,payment_id,entry_type,amount_toman,note,created_by) VALUES($s,$p,'payment',$a,$n,$u)";
            ledger.Parameters.AddWithValue("$s",supplierId); ledger.Parameters.AddWithValue("$p",paymentId); ledger.Parameters.AddWithValue("$a",amount);
            ledger.Parameters.AddWithValue("$n",method=="چک"?"پرداخت با چک صادرشده":$"پرداخت {method}"); ledger.Parameters.AddWithValue("$u",actorName); ledger.ExecuteNonQuery();
        }
        using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx; audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($u,'supplier_payment_recorded','supplier',$s,$d)";
            audit.Parameters.AddWithValue("$u",actorName); audit.Parameters.AddWithValue("$s",supplierId.ToString());
            audit.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(new{amount,method,paymentId,operationKey=normalizedOperationKey})); audit.ExecuteNonQuery();
        }
        tx.Commit(); return paymentId;
    }

    public long RecordStocktake(long variantId,int countedQuantity,string? note,string operationKey)
    {
        if(countedQuantity<0) throw new InvalidOperationException("موجودی شمارش‌شده نمی‌تواند منفی باشد.");
        if(string.IsNullOrWhiteSpace(operationKey) || operationKey.Trim().Length > 128) throw new InvalidOperationException("شناسه عملیات انبارگردانی الزامی است و نباید بیشتر از ۱۲۸ نویسه باشد.");
        var normalizedOperationKey=operationKey.Trim();
        var normalizedNote=string.IsNullOrWhiteSpace(note)?null:note.Trim();
        using var db=_database.OpenConnection(); using var tx=db.BeginTransaction(); var actorName=RequireManager(db,tx);

        using(var duplicate=db.CreateCommand())
        {
            duplicate.Transaction=tx;
            duplicate.CommandText="SELECT s.id,s.note,l.variant_id,l.counted_quantity FROM stocktake_sessions s LEFT JOIN stocktake_lines l ON l.session_id=s.id WHERE s.operation_key=$k";
            duplicate.Parameters.AddWithValue("$k",normalizedOperationKey);
            using var reader=duplicate.ExecuteReader();
            if(reader.Read())
            {
                var priorId=reader.GetInt64(0);
                var priorNote=reader.IsDBNull(1)?null:reader.GetString(1);
                var priorVariant=reader.IsDBNull(2)?(long?)null:reader.GetInt64(2);
                var priorCount=reader.IsDBNull(3)?(int?)null:reader.GetInt32(3);
                if(priorVariant!=variantId || priorCount!=countedQuantity || priorNote!=normalizedNote || reader.Read())
                    throw new InvalidOperationException("این شناسه عملیات قبلاً برای انبارگردانی با اطلاعات متفاوت استفاده شده است.");
                tx.Commit();
                return priorId;
            }
        }

        using var check=db.CreateCommand(); check.Transaction=tx; check.CommandText="SELECT stock_quantity FROM variants WHERE id=$v AND is_active=1"; check.Parameters.AddWithValue("$v",variantId);
        var scalar=check.ExecuteScalar(); if(scalar is null) throw new InvalidOperationException("تنوع کالا پیدا نشد."); var systemQty=Convert.ToInt32(scalar); var delta=countedQuantity-systemQty;

        using var head=db.CreateCommand(); head.Transaction=tx; head.CommandText="INSERT INTO stocktake_sessions(operation_key,note,created_by) VALUES($k,$n,$a)";
        head.Parameters.AddWithValue("$k",normalizedOperationKey);head.Parameters.AddWithValue("$n",(object?)normalizedNote??DBNull.Value);head.Parameters.AddWithValue("$a",actorName);head.CommandText += "; SELECT last_insert_rowid();";var sessionId=(long)head.ExecuteScalar()!;
        using(var line=db.CreateCommand()){line.Transaction=tx;line.CommandText="INSERT INTO stocktake_lines(session_id,variant_id,system_quantity,counted_quantity,difference) VALUES($s,$v,$old,$new,$d)";line.Parameters.AddWithValue("$s",sessionId);line.Parameters.AddWithValue("$v",variantId);line.Parameters.AddWithValue("$old",systemQty);line.Parameters.AddWithValue("$new",countedQuantity);line.Parameters.AddWithValue("$d",delta);line.ExecuteNonQuery();}
        using(var update=db.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE variants SET stock_quantity=$q WHERE id=$v AND is_active=1";update.Parameters.AddWithValue("$q",countedQuantity);update.Parameters.AddWithValue("$v",variantId);if(update.ExecuteNonQuery()!=1)throw new InvalidOperationException("به‌روزرسانی موجودی انبارگردانی انجام نشد.");}
        if(delta!=0) using(var move=db.CreateCommand()){move.Transaction=tx;move.CommandText="INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,reference_id,note,created_by) VALUES($v,'stocktake',$d,'stocktake',$s,$n,$a)";move.Parameters.AddWithValue("$v",variantId);move.Parameters.AddWithValue("$d",delta);move.Parameters.AddWithValue("$s",sessionId);move.Parameters.AddWithValue("$n",normalizedNote??"انبارگردانی");move.Parameters.AddWithValue("$a",actorName);move.ExecuteNonQuery();}
        using(var audit=db.CreateCommand()){audit.Transaction=tx;audit.CommandText="INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'stocktake_completed','variant',$v,$d)";audit.Parameters.AddWithValue("$a",actorName);audit.Parameters.AddWithValue("$v",variantId.ToString());audit.Parameters.AddWithValue("$d",System.Text.Json.JsonSerializer.Serialize(new{systemQty,countedQuantity,delta,sessionId}));audit.ExecuteNonQuery();}
        tx.Commit(); return sessionId;
    }

    public void MoveToDefective(long variantId, int quantity, string reason)
    {
        var normalizedReason = reason?.Trim() ?? "";
        if (variantId <= 0 || quantity <= 0 || normalizedReason.Length == 0 || normalizedReason.Length > 500)
            throw new InvalidOperationException("شناسه کالا، تعداد یا شرح کالای معیوب معتبر نیست؛ شرح حداکثر ۵۰۰ نویسه است.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        using (var update = db.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE variants SET stock_quantity=stock_quantity-$q,defective_quantity=defective_quantity+$q WHERE id=$v AND is_active=1 AND stock_quantity >= $q AND defective_quantity <= 2147483647-$q";
            update.Parameters.AddWithValue("$q", quantity);
            update.Parameters.AddWithValue("$v", variantId);
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("موجودی سالم کافی نیست یا کالا فعال و معتبر نیست.");
        }
        using (var defect = db.CreateCommand())
        {
            defect.Transaction = tx;
            defect.CommandText = "INSERT INTO defective_movements(variant_id,quantity,movement_type,note,created_by) VALUES($v,$q,'to_defective',$n,$a)";
            defect.Parameters.AddWithValue("$v", variantId);
            defect.Parameters.AddWithValue("$q", quantity);
            defect.Parameters.AddWithValue("$n", normalizedReason);
            defect.Parameters.AddWithValue("$a", actorName);
            defect.ExecuteNonQuery();
        }
        using (var movement = db.CreateCommand())
        {
            movement.Transaction = tx;
            movement.CommandText = "INSERT INTO stock_movements(variant_id,movement_type,quantity_delta,reference_type,note,created_by) VALUES($v,'defective_out',-$q,'defect',$n,$a)";
            movement.Parameters.AddWithValue("$v", variantId);
            movement.Parameters.AddWithValue("$q", quantity);
            movement.Parameters.AddWithValue("$n", normalizedReason);
            movement.Parameters.AddWithValue("$a", actorName);
            movement.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'stock_moved_to_defective','variant',$v,$d)";
            audit.Parameters.AddWithValue("$a", actorName);
            audit.Parameters.AddWithValue("$v", variantId.ToString());
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { quantity, reason = normalizedReason }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void DisposeDefective(long variantId, int quantity, string reason)
    {
        var normalizedReason = reason?.Trim() ?? "";
        if (variantId <= 0 || quantity <= 0 || normalizedReason.Length == 0 || normalizedReason.Length > 500)
            throw new InvalidOperationException("شناسه کالا، تعداد یا شرح امحای کالای معیوب معتبر نیست؛ شرح حداکثر ۵۰۰ نویسه است.");

        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var actorName = RequireManager(db, tx);
        using (var update = db.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE variants SET defective_quantity=defective_quantity-$q WHERE id=$v AND defective_quantity >= $q";
            update.Parameters.AddWithValue("$q", quantity);
            update.Parameters.AddWithValue("$v", variantId);
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("موجودی کالای معیوب کافی نیست یا کالا معتبر نیست.");
        }
        using (var record = db.CreateCommand())
        {
            record.Transaction = tx;
            record.CommandText = "INSERT INTO defective_movements(variant_id,quantity,movement_type,note,created_by) VALUES($v,$q,'disposed',$n,$a)";
            record.Parameters.AddWithValue("$v", variantId);
            record.Parameters.AddWithValue("$q", quantity);
            record.Parameters.AddWithValue("$n", normalizedReason);
            record.Parameters.AddWithValue("$a", actorName);
            record.ExecuteNonQuery();
        }
        using (var audit = db.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_log(actor,action,entity_type,entity_id,details_json) VALUES($a,'defective_disposed','variant',$v,$d)";
            audit.Parameters.AddWithValue("$a", actorName);
            audit.Parameters.AddWithValue("$v", variantId.ToString());
            audit.Parameters.AddWithValue("$d", System.Text.Json.JsonSerializer.Serialize(new { quantity, reason = normalizedReason }));
            audit.ExecuteNonQuery();
        }
        tx.Commit();
    }

}
